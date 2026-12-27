using Verso.Application.Mail;

namespace Verso.Application.Connections;

/// <summary>
/// Worker side of the Deliver via API step (ADR 0041). Checks in order: the path, the connection (exists, active, stored addresses valid, hosts allowed),
/// the connection's "Allow workflows to send" switch, for PUT, PATCH and DELETE also its "replace, change and delete" switch (ADR 0081), and only then decrypts the secret (in memory) and hands one request to the sender. Failures are results
/// with a code, never exceptions (except the caller's cancellation). Nothing is retried here; a sender's surprise is an unknown outcome.
/// </summary>
public sealed class ApiDeliveryService(IVersoDbContext db, ISecretProtector secrets, IApiDeliverySender sender, ApiConnectionOptions options) : IApiDelivery
{
    public const int MaxBodyBytes = 25 * 1024 * 1024;
    public const int MinResponseBytes = 1024;
    public const int MaxResponseBytesLimit = 256 * 1024;
    public const int MaxTimeoutSeconds = 60;

    public async Task<ApiDeliveryResult> RunAsync(ApiDeliveryRequest request, CancellationToken ct)
    {
        // Defence in depth: whatever the caller asked for, 1 KB..256 KB and 1..60 seconds (out of range is clamped, not refused).
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.Timeout.TotalSeconds, 1, MaxTimeoutSeconds));
        request = request with
        {
            MaxResponseBytes = Math.Clamp(request.MaxResponseBytes, MinResponseBytes, MaxResponseBytesLimit),
            Timeout = timeout,
        };

        if (!ApiFetchService.IsValidPath(request.Path) || !Executions.DeliverApiStep.Methods.ContainsKey(request.Method))
        {
            return ApiDeliveryResult.NotDelivered("api.bad_request");
        }

        if (request.Body is null || request.Body.Length > MaxBodyBytes)
        {
            return ApiDeliveryResult.NotDelivered("api.body_too_large");
        }

        var (connection, problem) = await ApiConnectionResolver.FindAsync(db, options, request.ConnectionKey, ct);
        if (connection is null)
        {
            return ApiDeliveryResult.NotDelivered(problem!);
        }

        if (!connection.AllowSending)
        {
            return ApiDeliveryResult.NotDelivered("api.sending_not_allowed"); // before the secret is decrypted
        }

        if (request.Method != Executions.DeliverApiStep.MethodPost && !connection.AllowModifying)
        {
            return ApiDeliveryResult.NotDelivered("api.modifying_not_allowed"); // likewise
        }

        var (settings, secretProblem) = ApiConnectionResolver.Settings(connection, secrets, timeout);
        if (settings is null)
        {
            return ApiDeliveryResult.NotDelivered(secretProblem!);
        }

        try
        {
            return await sender.SendAsync(settings, request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ApiDeliveryResult.Unknown(); // a sender should not throw; if it does, the request may have left: say nothing about why
        }
    }
}
