using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Verso.Application.Connections;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// Development only (ADR 0027 addendum 1): posts the Extract fields request to the developer's own model server (such as Ollama on
/// <c>http://localhost:11434/v1</c>). It sends ONLY to a loopback address (checked on the finished address before anything is sent), never follows redirects,
/// sends no credentials, and reads the answer exactly as the guarded sender does (at most the limit + 1 bytes, JSON only). The Worker registers it in place of
/// <see cref="HttpAiChatSender"/> only when <c>AiExtract:DevModelUrl</c> is set in the Development environment.
/// </summary>
public sealed class LocalDevChatSender(Func<HttpMessageHandler>? handlerFactory = null) : IAiChatSender
{
    public async Task<ApiFetchResult> PostAsync(ApiConnectionSettings settings, string path, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        if (!Uri.TryCreate(settings.BaseUrl.TrimEnd('/') + path, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !uri.IsLoopback || uri.UserInfo.Length > 0)
        {
            return Fail("api.bad_request", null, clock); // never anything but this machine
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        using var http = new HttpClient(handlerFactory?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = timeout }) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-extract-dev/1.0");
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            message.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            if (status == 404)
            {
                return ApiFetchResult.Success(404, null, 0, clock.ElapsedMilliseconds);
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
        catch (Exception ex) when (ex is HttpRequestException or SocketException or InvalidOperationException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return Fail(deadline.IsCancellationRequested ? "api.timeout" : "api.unreachable", null, clock);
        }
    }

    private static ApiFetchResult Fail(string code, int? status, Stopwatch clock) =>
        ApiFetchResult.Failure(code, ApiFetchResult.IsRetryable(code), status, clock.ElapsedMilliseconds);
}
