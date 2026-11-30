using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>
/// Gmail / Google Workspace through the Gmail REST API with <c>HttpClient</c> (no package), using a service account with domain-wide delegation (ADR 0024).
/// The secret is the service-account key file as JSON. A JWT is signed locally with the built-in <see cref="RSA"/> (RS256) and exchanged for a token that acts as the
/// mailbox's user; the token is used once and never stored. The token and API hosts are fixed in code: the key's own <c>token_uri</c> is ignored.
/// The delegation should name only the scope and the users the flows need: that, not Verso, is the real protection. For now it only lists the labels.
/// </summary>
public sealed class GmailMailboxReader(Func<HttpMessageHandler>? handlerFactory = null, TimeProvider? clock = null) : IMailboxReader
{
    internal const string TokenUrl = "https://oauth2.googleapis.com/token";
    internal const string ApiHost = "https://gmail.googleapis.com";
    internal const string Scope = "https://www.googleapis.com/auth/gmail.modify";

    public string Provider => MailboxProviders.Gmail;

    public async Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct)
    {
        if (!TryReadKey(settings.Secret, out var email, out var privateKey))
        {
            return MailboxProbeResult.Failure("mailbox.secret_invalid");
        }

        string assertion;
        try
        {
            assertion = SignJwt(email, privateKey, settings.Address, (clock ?? TimeProvider.System).GetUtcNow());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return MailboxProbeResult.Failure("mailbox.secret_invalid");
        }

        using var http = MailboxHttp.CreateClient(handlerFactory?.Invoke() ?? MailboxHttp.CreateHandler(settings.Timeout), settings.Timeout);
        try
        {
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(
                [
                    new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
                    new("assertion", assertion),
                ]),
            };
            using var tokenResponse = await http.SendAsync(tokenRequest, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!tokenResponse.IsSuccessStatusCode)
            {
                // 400 invalid_grant / unauthorized_client: the account is not delegated to this user or scope, or the key is wrong. Nothing of the answer is kept.
                return MailboxProbeResult.Failure(tokenResponse.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
                    ? "mailbox.access_denied"
                    : MailboxHttp.CodeForStatus((int)tokenResponse.StatusCode));
            }

            string? token;
            using (var tokenDoc = await MailboxHttp.ReadJsonAsync(tokenResponse, ct))
            {
                token = tokenDoc is not null && tokenDoc.RootElement.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            }

            if (string.IsNullOrEmpty(token))
            {
                return MailboxProbeResult.Failure("mailbox.protocol_error");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiHost}/gmail/v1/users/me/labels");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return MailboxProbeResult.Failure(MailboxHttp.CodeForStatus((int)response.StatusCode));
            }

            using var doc = await MailboxHttp.ReadJsonAsync(response, ct);
            if (doc is null)
            {
                return MailboxProbeResult.Failure("mailbox.protocol_error");
            }

            return MailboxProbeResult.Success(doc.RootElement.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array ? labels.GetArrayLength() : 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return MailboxProbeResult.Failure(MailboxHttp.CodeForException(ex, ct));
        }
    }

    public async Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct)
    {
        if (!TryReadKey(settings.Secret, out var email, out var privateKey))
        {
            throw new MailboxException("mailbox.secret_invalid");
        }

        string assertion;
        try
        {
            assertion = SignJwt(email, privateKey, settings.Address, (clock ?? TimeProvider.System).GetUtcNow());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new MailboxException("mailbox.secret_invalid");
        }

        var http = MailboxHttp.CreateClient(handlerFactory?.Invoke() ?? MailboxHttp.CreateHandler(settings.Timeout), settings.Timeout);
        try
        {
            string? token;
            try
            {
                using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
                {
                    Content = new FormUrlEncodedContent([new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"), new("assertion", assertion)]),
                };
                using var tokenResponse = await http.SendAsync(tokenRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!tokenResponse.IsSuccessStatusCode)
                {
                    throw new MailboxException(tokenResponse.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
                        ? "mailbox.access_denied"
                        : MailboxHttp.CodeForStatus((int)tokenResponse.StatusCode));
                }

                using var tokenDoc = await MailboxHttp.ReadJsonAsync(tokenResponse, ct);
                token = tokenDoc is not null && tokenDoc.RootElement.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            }
            catch (Exception ex) when (ex is not MailboxException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                throw new MailboxException(MailboxHttp.CodeForException(ex, ct));
            }

            return string.IsNullOrEmpty(token)
                ? throw new MailboxException("mailbox.protocol_error")
                : await GmailSession.OpenAsync(http, token, folder, ct);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    internal static bool TryReadKey(string secret, out string email, out string privateKey)
    {
        email = privateKey = "";
        try
        {
            using var doc = JsonDocument.Parse(secret);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("client_email", out var e) && e.ValueKind == JsonValueKind.String
                && doc.RootElement.TryGetProperty("private_key", out var k) && k.ValueKind == JsonValueKind.String)
            {
                email = e.GetString() ?? "";
                privateKey = k.GetString() ?? "";
            }
        }
        catch (JsonException)
        {
            // not JSON
        }

        return email.Length > 0 && privateKey.Length > 0;
    }

    /// <summary>A signed JWT (RS256) for the service account, acting as <paramref name="subject"/>; valid for 5 minutes.</summary>
    internal static string SignJwt(string issuer, string privateKeyPem, string subject, DateTimeOffset now)
    {
        var header = Base64Url(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = issuer,
            ["sub"] = subject,
            ["scope"] = Scope,
            ["aud"] = TokenUrl,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
        }));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{claims}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
