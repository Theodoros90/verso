using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Verso.Application.Connections;

/// <summary>
/// One request of the Deliver via API step (ADR 0041; <see cref="Method"/> POST, PUT, PATCH or DELETE, ADR 0081). <see cref="Path"/> is already resolved and URL-encoded piece by piece (single leading "/", no query or
/// fragment); the host is never part of the request: the connection fixes it. <see cref="Body"/> is sent as it is with <see cref="ContentType"/>;
/// an empty <see cref="ContentType"/> means no body at all. <see cref="FileName"/>, when set, goes in a <c>Content-Disposition: attachment</c> header. <see cref="IdempotencyKey"/> is the same on every attempt.
/// </summary>
public sealed record ApiDeliveryRequest(
    string ConnectionKey, string Path, byte[] Body, string ContentType, string? FileName, string IdempotencyKey, int MaxResponseBytes, TimeSpan Timeout, string Method = "POST")
{
    /// <summary>The path and body carry run data and the document: never printed (a record's ToString would otherwise list them).</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"ConnectionKey = {ConnectionKey}, Method = {Method}, Path = [redacted], Body = [{Body?.Length ?? 0} bytes redacted], ContentType = {ContentType}, IdempotencyKey = {IdempotencyKey}, MaxResponseBytes = {MaxResponseBytes}, Timeout = {Timeout}");
        return true;
    }
}

/// <summary>
/// The outcome of a delivery. Ok: the API answered 2xx; <see cref="Body"/> is its JSON answer when it was JSON within the limit (otherwise null: the delivery
/// still counts). A failure has a <see cref="Code"/> and Verso's own <see cref="Message"/>; <see cref="OutcomeUnknown"/> says the request may have been
/// received (a timeout, a connection lost after the request started, a 5xx, a surprise). <see cref="Rejected"/> says the API refused the request as invalid
/// (400, 404, 409, 410, 413, 415, 422): nothing delivered, the data's fault. Nothing here is ever retried automatically.
/// </summary>
public sealed record ApiDeliveryResult(string? Code, string? Message, bool OutcomeUnknown, int? HttpStatus, JsonElement? Body, long BytesSent, long ResponseBytes, long DurationMs)
{
    public bool Ok => Code is null;

    public bool Rejected => Code == "api.rejected";

    public static ApiDeliveryResult Success(int httpStatus, JsonElement? body, long bytesSent, long responseBytes, long durationMs) =>
        new(null, null, false, httpStatus, body, bytesSent, responseBytes, durationMs);

    /// <summary>Known not delivered: the request did not leave, or the API refused it.</summary>
    public static ApiDeliveryResult NotDelivered(string code, int? httpStatus = null, long durationMs = 0) =>
        new(code, ApiDeliveryMessages.For(code), false, httpStatus, null, 0, 0, durationMs);

    /// <summary>The request may have been received: <c>api.outcome_unknown</c>, whatever the cause (the cause is not kept: it could name the address).</summary>
    public static ApiDeliveryResult Unknown(int? httpStatus = null, long bytesSent = 0, long durationMs = 0) =>
        new("api.outcome_unknown", ApiDeliveryMessages.OutcomeUnknown, true, httpStatus, null, bytesSent, 0, durationMs);

    /// <summary>The answer is third-party data: ToString shows only its kind.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Code = {Code}, OutcomeUnknown = {OutcomeUnknown}, HttpStatus = {HttpStatus}, Body = {(Body is { } b ? $"[{b.ValueKind} redacted]" : "null")}, BytesSent = {BytesSent}, ResponseBytes = {ResponseBytes}, DurationMs = {DurationMs}");
        return true;
    }
}

/// <summary>Worker side of the Deliver via API step: resolves the connection (sending allowed) and sends one request (Worker only).</summary>
public interface IApiDelivery
{
    Task<ApiDeliveryResult> RunAsync(ApiDeliveryRequest request, CancellationToken ct);
}

/// <summary>Sends the one request with <c>HttpClient</c> (Infrastructure, Worker only): https only, no redirects, no blocked addresses, the host fixed by the connection.</summary>
public interface IApiDeliverySender
{
    Task<ApiDeliveryResult> SendAsync(ApiConnectionSettings settings, ApiDeliveryRequest request, CancellationToken ct);
}

/// <summary>Verso's own wording for the Deliver via API codes (never the API's text, the address or a secret).</summary>
public static class ApiDeliveryMessages
{
    public const string OutcomeUnknown =
        "The delivery's outcome is unknown: the request may have reached the API (a timeout, a lost connection or an error on the API's side). Check with the receiving system, by the step's idempotency key, before retrying the run.";

    public static string For(string code) => code switch
    {
        "api.outcome_unknown" => OutcomeUnknown,
        "api.sending_not_allowed" => "This API connection does not allow workflows to send. An administrator can switch 'Allow workflows to send' on in Configuration, Connections.",
        "api.modifying_not_allowed" => "This API connection only allows workflows to POST. An administrator can switch 'Allow workflows to replace, change and delete' on in Configuration, Connections. Nothing was sent.",
        "api.rejected" => "The API refused the delivery as invalid (HTTP 400, 404, 409, 410, 413, 415 or 422). Nothing was delivered.",
        "api.client_error" => "The API refused the request (an HTTP 4xx answer). Nothing was delivered. Check the path and the connection.",
        "api.bad_request" => "The request path is not valid.",
        "api.body_too_large" => "The document is larger than a delivery allows (25 MB).",
        "api.unreachable" => "The API could not be reached (the connection could not be opened). Nothing was sent. Check the address, the network, the firewall and any proxy.",
        "api.unauthorized" or "api.rate_limited" or "api.redirect_not_followed" or "api.certificate_untrusted" or "api.blocked_address" or "api.host_not_allowed"
            or "api.token_failed" or "api.secret_unreadable" or "api.connection_unavailable" => ApiProbeMessages.For(code) + " Nothing was delivered.",
        _ => "The delivery could not be made.",
    };
}
