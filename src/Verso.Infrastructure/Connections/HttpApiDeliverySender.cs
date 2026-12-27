using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using Verso.Application.Connections;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// Sends the one request of the Deliver via API step (ADR 0041, POST; ADR 0081, also PUT, PATCH and DELETE) with <c>HttpClient</c> (no new package), through the guards every API call uses
/// (<see cref="ApiHttp"/>): HTTPS only, no redirects, no cookies, connects only to allowed addresses, TLS 1.2 / 1.3, the address on the connection's host.
/// Never retried. What is known about the outcome decides the result: a failure before the request could leave (bad address, token, blocked address,
/// connection or TLS not established) or a 3xx / 4xx answer is "not delivered"; a timeout, a connection lost after it started, a 5xx or anything else is
/// "outcome unknown". The answer is kept only when it is JSON within the limit, and only as the parsed body.
/// </summary>
public sealed class HttpApiDeliverySender(Func<HttpMessageHandler>? handlerFactory = null) : IApiDeliverySender
{
    /// <summary>The API refused the request as invalid: the data's fault, nothing delivered.</summary>
    internal static bool IsRejection(int status) => status is 400 or 404 or 409 or 410 or 413 or 415 or 422;

    public async Task<ApiDeliveryResult> SendAsync(ApiConnectionSettings settings, ApiDeliveryRequest request, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        if (HttpApiFetchSender.TryBuildUri(settings, new ApiFetchRequest(request.ConnectionKey, request.Path, [], request.MaxResponseBytes, request.Timeout)) is not { } uri
            || (settings.AuthType == ApiAuthTypes.OAuthClientCredentials && !HttpApiFetchSender.IsPlainHttps(settings.TokenUrl)))
        {
            return ApiDeliveryResult.NotDelivered("api.bad_request");
        }

        // ONE deadline for the whole call: the token request, the delivery and the answer.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        var token = deadline.Token;

        using var http = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(request.Timeout)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-deliver/1.0");

        string? bearer = null;
        if (settings.AuthType == ApiAuthTypes.OAuthClientCredentials)
        {
            try
            {
                bearer = await ApiHttp.RequestTokenAsync(http, settings, token);
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or IOException
                                        or OperationCanceledException && !ct.IsCancellationRequested)
            {
                bearer = null; // the delivery itself never started
            }

            if (bearer is null)
            {
                return ApiDeliveryResult.NotDelivered("api.token_failed", null, clock.ElapsedMilliseconds);
            }
        }

        using var message = new HttpRequestMessage(new HttpMethod(request.Method), uri);
        message.Headers.Accept.ParseAdd("application/json");
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        ApiHttp.ApplyAuth(message, settings, bearer);
        message.Content = request.ContentType.Length > 0 ? Content(request) : request.Method == "DELETE" ? null : new ByteArrayContent([]); // no body: Content-Length: 0
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                return await ReadAnswerAsync(response, status, request, clock, token);
            }

            if (status >= 500 || status < 200)
            {
                return ApiDeliveryResult.Unknown(status, request.Body.Length, clock.ElapsedMilliseconds); // the API may have acted before failing
            }

            var code = IsRejection(status) ? "api.rejected" : ApiHttp.CodeForStatus(status);
            return ApiDeliveryResult.NotDelivered(code, status, clock.ElapsedMilliseconds); // 3xx never followed, 4xx refused
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ApiDeliveryResult.Unknown(null, request.Body.Length, clock.ElapsedMilliseconds); // a timeout: the request may have arrived
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or InvalidOperationException or UriFormatException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
            {
                return ApiDeliveryResult.Unknown(null, request.Body.Length, clock.ElapsedMilliseconds);
            }

            return NeverLeft(ex) is { } known
                ? ApiDeliveryResult.NotDelivered(known, null, clock.ElapsedMilliseconds)
                : ApiDeliveryResult.Unknown(null, request.Body.Length, clock.ElapsedMilliseconds);
        }
    }

    private static ByteArrayContent Content(ApiDeliveryRequest request)
    {
        var content = new ByteArrayContent(request.Body);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
        if (request.FileName is { Length: > 0 } fileName)
        {
            var disposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = fileName };
            if (fileName.All(c => c is >= ' ' and < (char)127 and not '"' and not '\\'))
            {
                disposition.FileName = "\"" + fileName + "\""; // plain ASCII: also as filename= for receivers that ignore filename*
            }

            content.Headers.ContentDisposition = disposition;
        }

        return content;
    }

    /// <summary>
    /// The code of a failure that happened before any byte of the request could leave (the name did not resolve, the address is blocked, the connection
    /// or TLS could not be established), or null when it may have left.
    /// </summary>
    internal static string? NeverLeft(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case BlockedAddressException:
                    return "api.blocked_address";
                case AuthenticationException:
                    return "api.certificate_untrusted";
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }:
                    return "api.unreachable";
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }:
                    return "api.certificate_untrusted";
            }
        }

        return null;
    }

    /// <summary>A 2xx: the answer is kept only when it is JSON within the limit; anything else (empty, not JSON, too large) is still a delivery, without a body.</summary>
    private static async Task<ApiDeliveryResult> ReadAnswerAsync(HttpResponseMessage response, int status, ApiDeliveryRequest request, Stopwatch clock, CancellationToken ct)
    {
        try
        {
            var read = await HttpApiFetchSender.ReadJsonAsync(response, status, request.MaxResponseBytes, clock, ct);
            return ApiDeliveryResult.Success(status, read.Ok ? read.Body : null, request.Body.Length, read.Ok ? read.ResponseBytes : 0, clock.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // The API said 2xx: the delivery happened even if its answer could not be read to the end.
            return ApiDeliveryResult.Success(status, null, request.Body.Length, 0, clock.ElapsedMilliseconds);
        }
    }
}
