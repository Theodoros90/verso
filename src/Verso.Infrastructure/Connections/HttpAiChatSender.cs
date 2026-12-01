using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Verso.Application.Connections;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// Posts the one chat-completions request of the Extract fields step (ADR 0027) with <c>HttpClient</c> (no new package), through the guards every API call of the
/// Worker uses (<see cref="ApiHttp"/>): HTTPS only, no redirects, no cookies, connects only to allowed addresses (checked when connecting), TLS 1.2 / 1.3, the
/// connection's authentication. The address is the connection's base plus a fixed path and must keep the base's host. One deadline covers the token request,
/// the POST and reading the answer, which is read at most to the limit + 1 bytes and must be JSON (read exactly as Fetch from API reads its answer). Results
/// carry Verso's codes, never the address, the body, the answer's text (except the parsed body) or a secret.
/// </summary>
public sealed class HttpAiChatSender(Func<HttpMessageHandler>? handlerFactory = null) : IAiChatSender
{
    public async Task<ApiFetchResult> PostAsync(ApiConnectionSettings settings, string path, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var request = new ApiFetchRequest("", path, [], maxResponseBytes, timeout);
        // Base + the fixed path (plus the API key for the "key in the address" kind); null unless it keeps the base's https host and port.
        if (HttpApiFetchSender.TryBuildUri(settings, request) is not { } uri
            || (settings.AuthType == ApiAuthTypes.OAuthClientCredentials && !HttpApiFetchSender.IsPlainHttps(settings.TokenUrl)))
        {
            return Fail("api.bad_request", null, clock);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;

        using var http = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(timeout)) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-extract/1.0");
        try
        {
            string? bearer = null;
            if (settings.AuthType == ApiAuthTypes.OAuthClientCredentials)
            {
                bearer = await ApiHttp.RequestTokenAsync(http, settings, token);
                if (bearer is null)
                {
                    return Fail("api.token_failed", null, clock);
                }
            }

            using var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            message.Headers.Accept.ParseAdd("application/json");
            ApiHttp.ApplyAuth(message, settings, bearer);

            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            if (status == 404)
            {
                return ApiFetchResult.Success(404, null, 0, clock.ElapsedMilliseconds); // the caller says what a missing endpoint means; the body is never read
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
        catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or InvalidOperationException or UriFormatException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return Fail(deadline.IsCancellationRequested ? "api.timeout" : ApiHttp.CodeForException(ex), null, clock);
        }
    }

    private static ApiFetchResult Fail(string code, int? status, Stopwatch clock) =>
        ApiFetchResult.Failure(code, ApiFetchResult.IsRetryable(code), status, clock.ElapsedMilliseconds);
}
