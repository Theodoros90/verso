using Verso.Application.Executions;
using Verso.Application.Mail;

namespace Verso.Application.Connections;

/// <summary>
/// Worker side of the Call SOAP service step (ADR 0082). Checks in the order of Deliver via API: the path, action and size, the connection (exists, active,
/// addresses valid, hosts allowed), its "Allow workflows to send" switch, and only then the secret is decrypted (in memory) and one request handed to the
/// sender. The switch is needed for a call marked as only reading too: that mark is the author's claim, and nothing in a SOAP request proves it.
/// Failures are results with a code, never exceptions (except the caller's cancellation).
/// </summary>
public sealed class SoapCallService(IVersoDbContext db, ISecretProtector secrets, ISoapSender sender, ApiConnectionOptions options) : ISoapCall
{
    public const int MinResponseBytes = 1024;
    public const int MaxResponseBytesLimit = 1024 * 1024;
    public const int MaxTimeoutSeconds = 60;

    public async Task<SoapCallResult> RunAsync(SoapCallRequest request, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, 1, MaxTimeoutSeconds));
        request = request with
        {
            MaxResponseBytes = Math.Clamp(request.MaxResponseBytes, MinResponseBytes, MaxResponseBytesLimit),
            Timeout = timeout,
        };

        if (!ApiFetchService.IsValidPath(request.Path) || CallSoapStep.CheckAction(request.Action) is not null)
        {
            return SoapCallResult.NotDone("api.bad_request");
        }

        if (request.Envelope is null || request.Envelope.Length > ApiDeliveryService.MaxBodyBytes)
        {
            return SoapCallResult.NotDone("api.body_too_large");
        }

        var (connection, problem) = await ApiConnectionResolver.FindAsync(db, options, request.ConnectionKey, ct);
        if (connection is null)
        {
            return SoapCallResult.NotDone(problem!);
        }

        if (!connection.AllowSending)
        {
            return SoapCallResult.NotDone("api.sending_not_allowed"); // before the secret is decrypted
        }

        var (settings, secretProblem) = ApiConnectionResolver.Settings(connection, secrets, timeout);
        if (settings is null)
        {
            return SoapCallResult.NotDone(secretProblem!);
        }

        SoapCallResult result;
        try
        {
            result = await sender.SendAsync(settings, request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            result = SoapCallResult.Doubtful("api.unreachable"); // a sender should not throw; if it does, the request may have left: say nothing about why
        }

        return ForEffect(result, request.Changes);
    }

    /// <summary>
    /// What a failure means for the step: a call that changes data is never retried, and is an unknown outcome when the request may have arrived; one that only
    /// reads is retried for the same causes as Fetch from API.
    /// </summary>
    public static SoapCallResult ForEffect(SoapCallResult result, bool changes) =>
        result.Code is not { } code ? result
        : !changes ? result with { Retryable = ApiFetchResult.IsRetryable(code) }
        : result.MayHaveArrived ? result with { Code = "soap.outcome_unknown", Retryable = false }
        : result with { Retryable = false };
}
