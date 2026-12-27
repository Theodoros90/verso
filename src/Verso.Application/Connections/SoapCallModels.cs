using System.Globalization;
using System.Text;

namespace Verso.Application.Connections;

/// <summary>
/// One request of the Call SOAP service step (ADR 0082). <see cref="Path"/> is resolved and URL-encoded, <see cref="Envelope"/> is the finished envelope.
/// <see cref="Changes"/>: the author says the operation changes data, so a doubtful outcome is unknown and nothing is retried.
/// </summary>
public sealed record SoapCallRequest(
    string ConnectionKey, string Path, string Version, string Action, byte[] Envelope, bool Changes, string RequestId, int MaxResponseBytes, TimeSpan Timeout)
{
    /// <summary>The path and envelope carry run-data values: never printed.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Path = [redacted], Version = {Version}, Action = {Action}, Envelope = [{Envelope?.Length ?? 0} bytes redacted], Changes = {Changes}, RequestId = {RequestId}, MaxResponseBytes = {MaxResponseBytes}, Timeout = {Timeout}");
        return true;
    }
}

/// <summary>
/// The outcome of a call. Ok: the service answered with an envelope without a fault (<see cref="Answer"/>), or accepted a one-way call without an answer
/// (null). <see cref="Fault"/>: it answered with a fault. Otherwise <see cref="Code"/> says why there is no answer and <see cref="MayHaveArrived"/> whether
/// the service may have acted on the request.
/// </summary>
public sealed record SoapCallResult(
    string? Code, bool MayHaveArrived, bool Retryable, int? HttpStatus, SoapEnvelope? Answer, SoapFault? Fault, long BytesSent, long ResponseBytes, long DurationMs)
{
    public bool Ok => Code is null && Fault is null;

    public static SoapCallResult Success(int httpStatus, SoapEnvelope? answer, long bytesSent, long responseBytes, long durationMs) =>
        new(null, true, false, httpStatus, answer, null, bytesSent, responseBytes, durationMs);

    public static SoapCallResult Faulted(int httpStatus, SoapFault fault, long bytesSent, long responseBytes, long durationMs) =>
        new(null, true, false, httpStatus, null, fault, bytesSent, responseBytes, durationMs);

    /// <summary>The request did not leave, or the service refused it before acting on it.</summary>
    public static SoapCallResult NotDone(string code, int? httpStatus = null, long durationMs = 0) =>
        new(code, false, false, httpStatus, null, null, 0, 0, durationMs);

    /// <summary>The request may have been received and acted on.</summary>
    public static SoapCallResult Doubtful(string code, int? httpStatus = null, long bytesSent = 0, long durationMs = 0) =>
        new(code, true, false, httpStatus, null, null, bytesSent, 0, durationMs);
}

/// <summary>Worker side of the Call SOAP service step: resolves the connection and sends one request (Worker only).</summary>
public interface ISoapCall
{
    Task<SoapCallResult> RunAsync(SoapCallRequest request, CancellationToken ct);
}

/// <summary>Sends the one request with <c>HttpClient</c> (Infrastructure, Worker only) through the guards every API call uses.</summary>
public interface ISoapSender
{
    Task<SoapCallResult> SendAsync(ApiConnectionSettings settings, SoapCallRequest request, CancellationToken ct);
}

/// <summary>Verso's own wording for the Call SOAP service codes (never the service's text, the address or a secret).</summary>
public static class SoapMessages
{
    public const string OutcomeUnknown =
        "The call's outcome is unknown: the service may have received the request and changed data (a timeout, a lost connection, an error without a SOAP fault, or an answer that can't be read). Check with the service, by the step's request id, before retrying the run.";

    public static string For(string code) => code switch
    {
        "soap.outcome_unknown" => OutcomeUnknown,
        "soap.answer_invalid" => "The service's answer is not a SOAP envelope Verso can read. Check that the path is the service's address and not a web page.",
        "soap.answer_too_large" => "The service's answer is larger than the step allows. Raise the limit, keep only the values you need, or ask the service for less.",
        "soap.version_mismatch" => "The service does not accept this SOAP version. Choose the other one in the step.",
        "soap.header_not_understood" => "The service does not understand a header of the request that must be understood. Check the step's SOAP header.",
        "soap.encoding_not_supported" => "The service does not support the encoding named in the request.",
        "api.client_error" => "The service refused the request (an HTTP 4xx answer without a SOAP fault). Check the path, the SOAP version and the action.",
        "api.server_error" => "The service failed (an HTTP 5xx answer without a SOAP fault).",
        "api.bad_request" => "The request path or action is not valid.",
        "api.body_too_large" => "The request is larger than a SOAP call allows (25 MB; a document in base64 is a third larger than its file).",
        "api.sending_not_allowed" => "This API connection does not allow workflows to send, which every SOAP call needs. An administrator can switch 'Allow workflows to send' on in Configuration, Connections.",
        _ => ApiFetchMessages.For(code),
    };

    /// <summary>An unhandled fault on the service's side. The code is the service's own, already cut to safe characters.</summary>
    public static string ReceiverFault(string faultCode, bool changes) =>
        $"The service answered with a SOAP fault ({faultCode}); its reason is not shown here because it may hold customer data. Connect the step's 'Fault' output to handle faults."
        + (changes ? " A fault does not prove that nothing changed: check with the service before retrying the run." : "");
}
