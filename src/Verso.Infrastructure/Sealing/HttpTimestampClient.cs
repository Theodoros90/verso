using System.Net.Http.Headers;
using Verso.Application.Sealing;
using Verso.Infrastructure.Connections;

namespace Verso.Infrastructure.Sealing;

/// <summary>Sends one RFC 3161 request to the timestamp server the administrator named and gives its answer's bytes.</summary>
public interface ITimestampClient
{
    /// <exception cref="PdfSealException"><c>seal.timestamp_failed</c>, retryable.</exception>
    Task<byte[]> AskAsync(Uri server, byte[] request, CancellationToken ct);
}

/// <summary>
/// http is allowed besides https: the answer is signed and checked against a certificate this server trusts, and the request holds only a hash. Redirects
/// are not followed and loopback or link-local addresses are refused, as for every other outgoing call.
/// </summary>
public sealed class HttpTimestampClient : ITimestampClient, IDisposable
{
    private const int MaxAnswerBytes = 64 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;

    public HttpTimestampClient() : this(ApiHttp.CreateHandler(TimeSpan.FromSeconds(10)))
    {
    }

    internal HttpTimestampClient(HttpMessageHandler handler) => _http = new HttpClient(handler) { Timeout = Timeout, MaxResponseContentBufferSize = MaxAnswerBytes };

    public async Task<byte[]> AskAsync(Uri server, byte[] request, CancellationToken ct)
    {
        try
        {
            using var content = new ByteArrayContent(request);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
            using var response = await _http.PostAsync(server, content, ct);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsByteArrayAsync(ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Unreachable, too slow, a refused address or too long an answer: the same to the run, which tries again.
        }

        throw CertificatePdfSeals.TimestampFailed();
    }

    public void Dispose() => _http.Dispose();
}
