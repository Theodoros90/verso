using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text.Json;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>
/// What the Microsoft Graph and Gmail readers share (ADR 0024): the guarded handler (https only, no redirects, no cookies, TLS 1.2 / 1.3), a bounded JSON read,
/// and the mapping of statuses and exceptions to Verso's own codes. The hosts are fixed in code, so nothing an administrator types decides where a request goes.
/// </summary>
internal static class MailboxHttp
{
    internal const int MaxJsonBytes = 1024 * 1024;

    internal static HttpMessageHandler CreateHandler(TimeSpan timeout) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // a redirect could lead somewhere the administrator never named
        UseCookies = false,
        ConnectTimeout = timeout,
        PooledConnectionLifetime = TimeSpan.FromSeconds(30),
        SslOptions = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
    };

    internal static HttpClient CreateClient(HttpMessageHandler handler, TimeSpan timeout)
    {
        var http = new HttpClient(handler) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-mailbox/1.0");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    /// <summary>Reads at most <see cref="MaxJsonBytes"/> of a JSON object answer; null when it is not one.</summary>
    internal static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while (buffer.Length < MaxJsonBytes && (read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxJsonBytes - buffer.Length)), ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        try
        {
            var doc = await JsonDocument.ParseAsync(buffer, cancellationToken: ct);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }

            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string CodeForStatus(int status) => status switch
    {
        401 => "mailbox.login_failed",
        403 => "mailbox.access_denied",
        404 => "mailbox.not_found",
        429 => "mailbox.timeout",
        _ => "mailbox.protocol_error",
    };

    internal static string CodeForException(Exception ex, CancellationToken callerToken)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            switch (e)
            {
                case AuthenticationException:
                    return "mailbox.certificate_untrusted";
                case TimeoutException:
                    return "mailbox.timeout";
                case TaskCanceledException when !callerToken.IsCancellationRequested:
                    return "mailbox.timeout"; // HttpClient reports its own timeout as a cancelled task
            }

            if (e.InnerException is null)
            {
                break;
            }
        }

        return "mailbox.unreachable";
    }
}
