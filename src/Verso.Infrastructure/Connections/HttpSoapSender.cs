using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using Verso.Application.Connections;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// Sends the one POST of the Call SOAP service step (ADR 0082) with <c>HttpClient</c>, through the guards every API call uses (<see cref="ApiHttp"/>): HTTPS
/// only, no redirects, no cookies, only allowed addresses, the address on the connection's host. Unlike the other senders it reads the answer of a 4xx or 5xx
/// too, because SOAP reports its faults with them. Never retries. Whether the service may have acted on the request is part of every failure.
/// </summary>
public sealed class HttpSoapSender(Func<HttpMessageHandler>? handlerFactory = null) : ISoapSender
{
    public async Task<SoapCallResult> SendAsync(ApiConnectionSettings settings, SoapCallRequest request, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        if (HttpApiFetchSender.TryBuildUri(settings, new ApiFetchRequest(request.ConnectionKey, request.Path, [], request.MaxResponseBytes, request.Timeout)) is not { } uri
            || (settings.AuthType == ApiAuthTypes.OAuthClientCredentials && !HttpApiFetchSender.IsPlainHttps(settings.TokenUrl)))
        {
            return SoapCallResult.NotDone("api.bad_request");
        }

        // ONE deadline for the whole call: the token request, the call and the answer.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        var token = deadline.Token;

        using var http = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(request.Timeout)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-soap/1.0");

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
                bearer = null; // the call itself never started
            }

            if (bearer is null)
            {
                return SoapCallResult.NotDone("api.token_failed", null, clock.ElapsedMilliseconds);
            }
        }

        using var message = Message(uri, request);
        ApiHttp.ApplyAuth(message, settings, bearer);
        var sent = request.Envelope.LongLength;
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            return await ReadAsync(response, request, clock, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SoapCallResult.Doubtful("api.timeout", null, sent, clock.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or InvalidOperationException or UriFormatException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
            {
                return SoapCallResult.Doubtful("api.timeout", null, sent, clock.ElapsedMilliseconds);
            }

            return HttpApiDeliverySender.NeverLeft(ex) is { } known
                ? SoapCallResult.NotDone(known, null, clock.ElapsedMilliseconds)
                : SoapCallResult.Doubtful("api.unreachable", null, sent, clock.ElapsedMilliseconds);
        }
    }

    private static HttpRequestMessage Message(Uri uri, SoapCallRequest request)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(request.Envelope) };
        var soap12 = request.Version == SoapEnvelope.Version12;
        var type = new MediaTypeHeaderValue(soap12 ? "application/soap+xml" : "text/xml") { CharSet = "utf-8" };
        if (soap12)
        {
            if (request.Action.Length > 0)
            {
                type.Parameters.Add(new NameValueHeaderValue("action", $"\"{request.Action}\""));
            }
        }
        else
        {
            message.Headers.TryAddWithoutValidation("SOAPAction", $"\"{request.Action}\""); // required by 1.1, also when empty
        }

        message.Content.Headers.ContentType = type;
        message.Headers.Accept.ParseAdd(soap12 ? "application/soap+xml" : "text/xml");
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.RequestId);
        return message;
    }

    private static async Task<SoapCallResult> ReadAsync(HttpResponseMessage response, SoapCallRequest request, Stopwatch clock, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var sent = request.Envelope.LongLength;
        if (status is >= 300 and < 400)
        {
            return SoapCallResult.NotDone(ApiHttp.CodeForStatus(status), status, clock.ElapsedMilliseconds); // never followed
        }

        using var buffer = new MemoryStream();
        var tooLarge = response.Content.Headers.ContentLength > request.MaxResponseBytes;
        if (!tooLarge)
        {
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                await ApiHttp.CopyLimitedAsync(stream, buffer, request.MaxResponseBytes + 1, ct);
                tooLarge = buffer.Length > request.MaxResponseBytes;
            }
            catch (Exception ex) when (status is < 200 or >= 300 && ex is HttpRequestException or IOException)
            {
                buffer.SetLength(0); // an error answer cut off: its status still says what happened
            }
        }

        var envelope = tooLarge || buffer.Length == 0 ? null : SoapEnvelope.Read(buffer.ToArray(), response.Content.Headers.ContentType?.CharSet);
        if (envelope?.Fault is { } fault)
        {
            return SoapCallResult.Faulted(status, fault, sent, buffer.Length, clock.ElapsedMilliseconds);
        }

        if (status is >= 200 and < 300)
        {
            // A one-way operation answers with nothing. An answer that can't be read may hold a fault, so it is not taken as a success.
            return tooLarge ? SoapCallResult.Doubtful("soap.answer_too_large", status, sent, clock.ElapsedMilliseconds)
                : buffer.Length == 0 && request.Changes || envelope is not null ? SoapCallResult.Success(status, envelope, sent, buffer.Length, clock.ElapsedMilliseconds)
                : SoapCallResult.Doubtful("soap.answer_invalid", status, sent, clock.ElapsedMilliseconds);
        }

        return status is >= 500 or < 200
            ? SoapCallResult.Doubtful("api.server_error", status, sent, clock.ElapsedMilliseconds)
            : SoapCallResult.NotDone(status == 404 ? "api.client_error" : ApiHttp.CodeForStatus(status), status, clock.ElapsedMilliseconds);
    }
}
