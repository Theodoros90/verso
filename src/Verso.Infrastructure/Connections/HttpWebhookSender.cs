using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Verso.Application.Connections;
using Verso.Application.Webhooks;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// Posts one webhook message (ADR 0083) through the guards every API call uses (<see cref="ApiHttp"/>): HTTPS only, no redirects, only allowed addresses,
/// the address on the connection's host. Any 2xx is delivered; the answer's body is never read.
/// </summary>
public sealed class HttpWebhookSender(Func<HttpMessageHandler>? handlerFactory = null) : IWebhookSender
{
    public async Task<WebhookSendResult> SendAsync(ApiConnectionSettings settings, WebhookRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(request);
        var clock = Stopwatch.StartNew();
        WebhookSendResult Failed(string code, int? status = null) => new(code, status, clock.ElapsedMilliseconds);

        if (HttpApiFetchSender.TryBuildUri(settings, new ApiFetchRequest("", request.Path, [], 0, request.Timeout)) is not { } uri
            || (settings.AuthType == ApiAuthTypes.OAuthClientCredentials && !HttpApiFetchSender.IsPlainHttps(settings.TokenUrl)))
        {
            return Failed("api.bad_request");
        }

        // One deadline for the token request and the message.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        using var http = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(request.Timeout)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-webhook/1.0");
        try
        {
            string? bearer = null;
            if (settings.AuthType == ApiAuthTypes.OAuthClientCredentials && (bearer = await ApiHttp.RequestTokenAsync(http, settings, deadline.Token)) is null)
            {
                return Failed("api.token_failed");
            }

            using var message = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.Body)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
            };
            message.Headers.TryAddWithoutValidation("webhook-id", request.Id);
            message.Headers.TryAddWithoutValidation("webhook-timestamp", request.Timestamp.ToString(CultureInfo.InvariantCulture));
            message.Headers.TryAddWithoutValidation("webhook-signature", request.Signature);
            ApiHttp.ApplyAuth(message, settings, bearer);

            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            return status is >= 200 and < 300 ? new WebhookSendResult(null, status, clock.ElapsedMilliseconds) : Failed(ApiHttp.CodeForStatus(status), status);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed("api.timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or InvalidOperationException or UriFormatException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return Failed(deadline.IsCancellationRequested ? "api.timeout" : HttpApiDeliverySender.NeverLeft(ex) ?? ApiHttp.CodeForException(ex));
        }
    }
}
