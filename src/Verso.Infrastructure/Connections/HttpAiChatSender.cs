using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Verso.Application.Connections;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// Posts the one request of an AI feature (ADR 0027; the formats of ADR 0088 too) with <c>HttpClient</c> (no new package), through the guards every API call of the
/// Worker uses (<see cref="ApiHttp"/>): HTTPS only, no redirects, no cookies, connects only to allowed addresses (checked when connecting), TLS 1.2 / 1.3, the
/// connection's authentication. The address is the connection's base plus a fixed path and must keep the base's host. One deadline covers the token request,
/// the POST and reading the answer, which is read at most to the limit + 1 bytes and must be JSON (read exactly as Fetch from API reads its answer). Results
/// carry Verso's codes, never the address, the body, the answer's text (except the parsed body) or a secret.
/// </summary>
public sealed class HttpAiChatSender(Func<HttpMessageHandler>? handlerFactory = null, TimeProvider? time = null) : IGuardedAiChatSender
{
    private const int MaxErrorBytes = 16 * 1024;

    public async Task<ApiFetchResult> PostAsync(ApiConnectionSettings settings, string path, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var request = new ApiFetchRequest("", path, [], maxResponseBytes, timeout);
        var signsIn = ApiAuthTypes.UsesTokenEndpoint(settings.AuthType) || settings.AuthType == ApiAuthTypes.GoogleServiceAccount;
        // Base + the fixed path (plus the API key for the "key in the address" kind); null unless it keeps the base's https host and port.
        if (HttpApiFetchSender.TryBuildUri(settings, request) is not { } uri
            || (signsIn && !HttpApiFetchSender.IsPlainHttps(settings.TokenUrl)))
        {
            return Fail("api.bad_request", null, clock);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;

        using var http = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(timeout, settings.OnlyNetworks)) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-extract/1.0");
        try
        {
            string? bearer = null;
            if (signsIn)
            {
                // Its own connection: the token endpoint may be outside the bank, the model server may not.
                using var signIn = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(timeout)) { Timeout = timeout };
                bearer = settings.AuthType == ApiAuthTypes.GoogleServiceAccount
                    ? await ApiHttp.RequestGoogleTokenAsync(signIn, settings, (time ?? TimeProvider.System).GetUtcNow(), token)
                    : await ApiHttp.RequestTokenAsync(signIn, settings, token);
                if (bearer is null)
                {
                    return Fail("api.token_failed", null, clock);
                }
            }

            using var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            message.Headers.Accept.ParseAdd("application/json");
            ApiHttp.ApplyAuth(message, settings, bearer);
            foreach (var (name, value) in settings.Headers)
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }

            var aws = settings.AuthType == ApiAuthTypes.AwsSignature;
            if (aws)
            {
                AwsSignature.Sign(message, body, settings.AuthName, settings.Secret, settings.Scope, "bedrock", (time ?? TimeProvider.System).GetUtcNow());
            }

            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            if (status == 404)
            {
                return ApiFetchResult.Success(404, null, 0, clock.ElapsedMilliseconds); // the caller says what a missing endpoint means; the body is never read
            }

            if (status == 400 && await RefusalAsync(response, token) is { } refusal)
            {
                return Fail(refusal, status, clock);
            }

            if (aws && status is 408 or 424)
            {
                return Fail("api.server_error", status, clock); // Bedrock: the model timed out or failed, so another try can work
            }

            if (status is < 200 or >= 300)
            {
                return Fail(ApiHttp.CodeForStatus(status), status, clock);
            }

            return await HttpApiFetchSender.ReadJsonAsync(response, status, maxResponseBytes, clock, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("api.timeout", null, clock);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or InvalidOperationException or UriFormatException or AddressNotInternalException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return Fail(deadline.IsCancellationRequested ? "api.timeout" : ApiHttp.CodeForException(ex), null, clock);
        }
    }

    /// <summary>What a provider says when an answer schema is more than it can take. Only Google's first wording is documented; the others are best guesses (ADR 0088).</summary>
    private static readonly string[] SchemaTooLarge = ["too many states", "schema is too complex", "grammar is too large", "too many parameters with union types"];

    /// <summary>
    /// The code for a 400 answer from the provider's content filter (ADR 0087) or about a schema that is too large (ADR 0088), else null: at most 16 KB is
    /// read, only the error's code and message are looked at, nothing is kept.
    /// </summary>
    private static async Task<string?> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var limited = new MemoryStream();
        await ApiHttp.CopyLimitedAsync(stream, limited, MaxErrorBytes, ct);
        limited.Position = 0;
        try
        {
            using var body = await JsonDocument.ParseAsync(limited, cancellationToken: ct);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : root; // Bedrock has no "error" around it
            if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() == "content_filter")
            {
                return "ai.content_filtered";
            }

            return error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && SchemaTooLarge.Any(t => m.GetString()!.Contains(t, StringComparison.OrdinalIgnoreCase))
                ? "ai.schema_too_large"
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ApiFetchResult Fail(string code, int? status, Stopwatch clock) =>
        ApiFetchResult.Failure(code, ApiFetchResult.IsRetryable(code), status, clock.ElapsedMilliseconds);
}
