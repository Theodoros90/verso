using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Signatures;

namespace Verso.Infrastructure.Connections;

/// <summary>
/// DocuSign's eSignature REST API with <c>HttpClient</c> (ADR 0042; no package). Signs in with the JWT grant: a JWT signed RS256 with the connection's
/// private key (<see cref="CreateAssertion"/>) exchanged at the environment's fixed sign-in host for an access token, kept in memory until five minutes
/// before it expires, with the account's API address from <c>userinfo</c> (only <c>https://*.docusign.net</c>). Every call goes through the shared guarded
/// handler (<see cref="ApiHttp"/>: no redirects, no cookies, TLS 1.2 / 1.3, blocked addresses refused). Answers are read with a size limit; DocuSign's
/// messages are never passed on (they can name people), only its error constants.
/// </summary>
public sealed class HttpDocuSignClient(Func<HttpMessageHandler>? handlerFactory = null, TimeProvider? clock = null) : IDocuSignClient
{
    private const int MaxJsonBytes = 256 * 1024;
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    /// <summary>A signed-in session: the token, the account's API address and name, and when the token stops being used.</summary>
    private sealed record Session(string AccessToken, Uri BaseUri, string? AccountName, DateTimeOffset UseUntil);

    public async Task<SignatureProbeResult> ProbeAsync(DocuSignSettings settings, CancellationToken ct)
    {
        using var deadline = Deadline(settings, ct);
        using var http = Client(settings);
        try
        {
            var (session, code) = await SignInAsync(http, settings, fresh: true, deadline.Token);
            return session is null ? SignatureProbeResult.Failure(code!) : SignatureProbeResult.Success(session.AccountName);
        }
        catch (Exception ex) when (Transport(ex, ct) is { } code)
        {
            return SignatureProbeResult.Failure(code);
        }
    }

    public async Task<SignatureSendResult> SendAsync(DocuSignSettings settings, EnvelopeDraft draft, CancellationToken ct)
    {
        var started = _clock.GetTimestamp();
        using var deadline = Deadline(settings, ct);
        using var http = Client(settings);
        Session? session;
        try
        {
            string? code;
            (session, code) = await SignInAsync(http, settings, fresh: false, deadline.Token);
            if (session is null)
            {
                return SignatureSendResult.NotSent(code!, null, Elapsed(started));
            }
        }
        catch (Exception ex) when (Transport(ex, ct) is { } code)
        {
            return SignatureSendResult.NotSent(code, null, Elapsed(started)); // the envelope request never started
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, AccountUri(session, settings, "envelopes"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        message.Headers.Accept.ParseAdd("application/json");
        message.Content = new StringContent(EnvelopeJson(draft), Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                // Created. An answer that can't be read still means the envelope exists, but without its id Verso can't follow it: unknown.
                var body = await ReadJsonAsync(response, deadline.Token);
                var id = body?["envelopeId"]?.GetValueKind() == JsonValueKind.String ? body["envelopeId"]!.GetValue<string>() : null;
                return SignatureRules.IsValidEnvelopeId(id) ? SignatureSendResult.Success(id!, status, Elapsed(started)) : SignatureSendResult.Unknown(status, Elapsed(started));
            }

            if (status >= 500 || status < 200)
            {
                return SignatureSendResult.Unknown(status, Elapsed(started)); // DocuSign may have created it before failing
            }

            if (status == 400)
            {
                var body = await ReadJsonAsync(response, deadline.Token);
                return SignatureSendResult.Refused(ErrorConstant(body), status, Elapsed(started));
            }

            if (status == 401)
            {
                _sessions.TryRemove(CacheKey(settings), out _); // the token may have been revoked: sign in afresh next time
            }

            return SignatureSendResult.NotSent(CodeForStatus(status), status, Elapsed(started));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SignatureSendResult.Unknown(null, Elapsed(started)); // a timeout: the request may have arrived
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or IOException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            if (!deadline.IsCancellationRequested && HttpApiDeliverySender.NeverLeft(ex) is { } known)
            {
                return SignatureSendResult.NotSent(SignatureCode(known), null, Elapsed(started));
            }

            return SignatureSendResult.Unknown(null, Elapsed(started));
        }
    }

    public async Task<SignatureStatusResult> StatusAsync(DocuSignSettings settings, string envelopeId, CancellationToken ct)
    {
        if (!SignatureRules.IsValidEnvelopeId(envelopeId))
        {
            return SignatureStatusResult.Failure("signature.not_found");
        }

        using var deadline = Deadline(settings, ct);
        using var http = Client(settings);
        try
        {
            var (session, code) = await SignInAsync(http, settings, fresh: false, deadline.Token);
            if (session is null)
            {
                return SignatureStatusResult.Failure(code!);
            }

            using var message = new HttpRequestMessage(HttpMethod.Get, AccountUri(session, settings, "envelopes/" + Uri.EscapeDataString(envelopeId)));
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            message.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is not (>= 200 and < 300))
            {
                Forget(settings, status);
                return SignatureStatusResult.Failure(status == 404 ? "signature.not_found" : CodeForStatus(status));
            }

            var body = await ReadJsonAsync(response, deadline.Token);
            var value = body?["status"]?.GetValueKind() == JsonValueKind.String ? body["status"]!.GetValue<string>() : null;
            return value is { Length: > 0 and <= 32 } && value.All(char.IsAsciiLetter)
                ? SignatureStatusResult.Of(value.ToLowerInvariant())
                : SignatureStatusResult.Failure("signature.bad_answer");
        }
        catch (Exception ex) when (Transport(ex, ct) is { } code)
        {
            return SignatureStatusResult.Failure(code);
        }
    }

    public async Task<SignatureDownloadResult> DownloadAsync(DocuSignSettings settings, string envelopeId, int maxBytes, CancellationToken ct)
    {
        if (!SignatureRules.IsValidEnvelopeId(envelopeId))
        {
            return SignatureDownloadResult.Failure("signature.not_found");
        }

        // A large PDF takes longer than a status: at least two minutes for the download.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(settings.Timeout > TimeSpan.FromMinutes(2) ? settings.Timeout : TimeSpan.FromMinutes(2));
        using var http = Client(settings);
        try
        {
            var (session, code) = await SignInAsync(http, settings, fresh: false, deadline.Token);
            if (session is null)
            {
                return SignatureDownloadResult.Failure(code!);
            }

            using var message = new HttpRequestMessage(HttpMethod.Get, AccountUri(session, settings, "envelopes/" + Uri.EscapeDataString(envelopeId) + "/documents/combined"));
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            message.Headers.Accept.ParseAdd("application/pdf");
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is not (>= 200 and < 300))
            {
                Forget(settings, status);
                return SignatureDownloadResult.Failure(status == 404 ? "signature.not_found" : CodeForStatus(status));
            }

            var bytes = await ReadLimitedAsync(response, maxBytes, deadline.Token);
            if (bytes is null)
            {
                return SignatureDownloadResult.Failure("signature.document_too_large");
            }

            return bytes.Length >= 5 && bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8)
                ? SignatureDownloadResult.Of(bytes)
                : SignatureDownloadResult.Failure("signature.bad_answer");
        }
        catch (Exception ex) when (Transport(ex, ct) is { } code)
        {
            return SignatureDownloadResult.Failure(code);
        }
    }

    /// <summary>
    /// The JWT of DocuSign's JWT grant: header <c>{alg: RS256, typ: JWT}</c>, payload <c>iss</c> (integration key), <c>sub</c> (user id), <c>aud</c> (the
    /// sign-in host), <c>iat</c>, <c>exp</c> (one hour) and <c>scope</c> (<c>signature impersonation</c>), signed with the connection's RSA key (PKCS#1 v1.5,
    /// SHA-256). Null when the key can't be read.
    /// </summary>
    internal static string? CreateAssertion(DocuSignSettings settings, DateTimeOffset now)
    {
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(settings.PrivateKeyPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return null;
        }

        if (rsa.KeySize < 2048)
        {
            return null;
        }

        var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8.ToArray());
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = settings.IntegrationKey.ToString("D"),
            sub = settings.UserId.ToString("D"),
            aud = settings.AuthHost,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddHours(1).ToUnixTimeSeconds(),
            scope = "signature impersonation",
        }));
        var signingInput = header + "." + payload;
        try
        {
            var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return signingInput + "." + Base64Url(signature);
        }
        catch (CryptographicException)
        {
            return null; // a public key pasted where the private one belongs
        }
    }

    /// <summary>The envelope request (DocuSign's <c>EnvelopeDefinition</c>): one document, the signers, the email, the expiry, the hidden request key.</summary>
    internal static string EnvelopeJson(EnvelopeDraft draft)
    {
        var signers = new JsonArray();
        for (var i = 0; i < draft.Signers.Count; i++)
        {
            var s = draft.Signers[i];
            var signer = new JsonObject
            {
                ["email"] = s.Email,
                ["name"] = s.Name,
                ["recipientId"] = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["routingOrder"] = s.RoutingOrder.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            if (draft.Anchor is { Length: > 0 } anchor)
            {
                signer["tabs"] = new JsonObject
                {
                    ["signHereTabs"] = new JsonArray(new JsonObject
                    {
                        ["anchorString"] = anchor.Replace("{n}", (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
                        ["anchorUnits"] = "pixels",
                        ["anchorXOffset"] = "0",
                        ["anchorYOffset"] = "0",
                        ["anchorIgnoreIfNotPresent"] = "false",
                    }),
                };
            }

            signers.Add(signer);
        }

        var envelope = new JsonObject
        {
            ["emailSubject"] = draft.Subject,
            ["status"] = "sent",
            ["documents"] = new JsonArray(new JsonObject
            {
                ["documentId"] = "1",
                ["name"] = draft.DocumentName,
                ["fileExtension"] = draft.DocumentExtension,
                ["documentBase64"] = Convert.ToBase64String(draft.Content),
            }),
            ["recipients"] = new JsonObject { ["signers"] = signers },
            ["notification"] = new JsonObject
            {
                ["useAccountDefaults"] = "false",
                ["expirations"] = new JsonObject
                {
                    ["expireEnabled"] = "true",
                    ["expireAfter"] = draft.ExpireDays.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["expireWarn"] = Math.Max(1, draft.ExpireDays - 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
            ["customFields"] = new JsonObject
            {
                ["textCustomFields"] = new JsonArray(new JsonObject
                {
                    ["name"] = Application.Executions.RequestSignatureStep.CustomFieldName,
                    ["value"] = draft.RequestKey,
                    ["show"] = "false",
                    ["required"] = "false",
                }),
            },
        };
        if (draft.Message is { Length: > 0 } blurb)
        {
            envelope["emailBlurb"] = blurb;
        }

        return envelope.ToJsonString();
    }

    /// <summary>
    /// A cached session, or a fresh one: the JWT exchanged for a token at <c>/oauth/token</c>, then <c>/oauth/userinfo</c> for the account. Returns a code
    /// (never DocuSign's text) when it can't sign in or the account is not there.
    /// </summary>
    private async Task<(Session? Session, string? Code)> SignInAsync(HttpClient http, DocuSignSettings settings, bool fresh, CancellationToken ct)
    {
        var cacheKey = CacheKey(settings);
        var now = _clock.GetUtcNow();
        if (!fresh && _sessions.TryGetValue(cacheKey, out var cached) && cached.UseUntil > now)
        {
            return (cached, null);
        }

        if (CreateAssertion(settings, now) is not { } assertion)
        {
            return (null, "signature.key_invalid");
        }

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"https://{settings.AuthHost}/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion,
            }),
        };
        tokenRequest.Headers.Accept.ParseAdd("application/json");
        string token;
        TimeSpan lifetime;
        using (var response = await http.SendAsync(tokenRequest, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            var status = (int)response.StatusCode;
            var body = await ReadJsonAsync(response, ct);
            if (status is not (>= 200 and < 300))
            {
                var error = body?["error"]?.GetValueKind() == JsonValueKind.String ? body["error"]!.GetValue<string>() : null;
                return (null, error == "consent_required" ? "signature.consent_required"
                    : status is 400 or 401 ? "signature.login_failed"
                    : CodeForStatus(status));
            }

            if (body?["access_token"]?.GetValueKind() != JsonValueKind.String || body["access_token"]!.GetValue<string>() is not { Length: > 0 and < 8192 } accessToken)
            {
                return (null, "signature.bad_answer");
            }

            token = accessToken;
            lifetime = body["expires_in"]?.GetValueKind() == JsonValueKind.Number && body["expires_in"]!.GetValue<double>() is var seconds && seconds > 0
                ? TimeSpan.FromSeconds(Math.Min(seconds, 24 * 3600))
                : TimeSpan.FromHours(1);
        }

        using var userInfo = new HttpRequestMessage(HttpMethod.Get, $"https://{settings.AuthHost}/oauth/userinfo");
        userInfo.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        userInfo.Headers.Accept.ParseAdd("application/json");
        using (var response = await http.SendAsync(userInfo, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            var status = (int)response.StatusCode;
            if (status is not (>= 200 and < 300))
            {
                return (null, status is 401 or 403 ? "signature.login_failed" : CodeForStatus(status));
            }

            var body = await ReadJsonAsync(response, ct);
            if (body?["accounts"] is not JsonArray accounts)
            {
                return (null, "signature.bad_answer");
            }

            foreach (var account in accounts.OfType<JsonObject>())
            {
                var id = account["account_id"]?.GetValueKind() == JsonValueKind.String ? account["account_id"]!.GetValue<string>() : null;
                if (!Guid.TryParse(id, out var accountId) || accountId != settings.AccountId)
                {
                    continue;
                }

                var baseUri = SignatureRules.AcceptableBaseUri(account["base_uri"]?.GetValueKind() == JsonValueKind.String ? account["base_uri"]!.GetValue<string>() : null);
                if (baseUri is null)
                {
                    return (null, "signature.account_not_found");
                }

                var name = account["account_name"]?.GetValueKind() == JsonValueKind.String ? account["account_name"]!.GetValue<string>() : null;
                var session = new Session(token, baseUri, name is { Length: > 0 } ? new string(name.Where(c => !char.IsControl(c)).ToArray()) : null,
                    now + (lifetime > TokenMargin * 2 ? lifetime - TokenMargin : lifetime / 2));
                _sessions[cacheKey] = session;
                return (session, null);
            }

            return (null, "signature.account_not_found");
        }
    }

    private static Uri AccountUri(Session session, DocuSignSettings settings, string relative) =>
        new(session.BaseUri, $"restapi/v2.1/accounts/{settings.AccountId:D}/{relative}");

    /// <summary>The cache key: a hash of everything that decides the session, so a changed key or account never reuses an old token.</summary>
    private static string CacheKey(DocuSignSettings s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{s.Environment}|{s.IntegrationKey:N}|{s.UserId:N}|{s.AccountId:N}|{s.PrivateKeyPem}")));

    private void Forget(DocuSignSettings settings, int status)
    {
        if (status == 401)
        {
            _sessions.TryRemove(CacheKey(settings), out _);
        }
    }

    private HttpClient Client(DocuSignSettings settings)
    {
        var http = new HttpClient(handlerFactory?.Invoke() ?? ApiHttp.CreateHandler(settings.Timeout)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verso-esignature/1.0");
        return http;
    }

    private static CancellationTokenSource Deadline(DocuSignSettings settings, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(settings.Timeout);
        return deadline;
    }

    /// <summary>The code of a transport failure (for calls that change nothing), or null to let the exception through (the caller's cancellation).</summary>
    private static string? Transport(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return null;
        }

        return ex switch
        {
            OperationCanceledException => "signature.timeout",
            HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or IOException or InvalidOperationException or UriFormatException
                => HttpApiDeliverySender.NeverLeft(ex) is { } known ? SignatureCode(known) : "signature.unreachable",
            JsonException => "signature.bad_answer",
            _ => null,
        };
    }

    private static string SignatureCode(string apiCode) => apiCode switch
    {
        "api.certificate_untrusted" => "signature.certificate_untrusted",
        _ => "signature.unreachable", // unreachable or a blocked address: DocuSign could not be reached
    };

    private static string CodeForStatus(int status) => status switch
    {
        401 or 403 => "signature.unauthorized",
        404 => "signature.not_found",
        429 => "signature.rate_limited",
        >= 500 => "signature.server_error",
        _ => "signature.bad_answer",
    };

    /// <summary>DocuSign's error constant (such as <c>INVALID_EMAIL_ADDRESS_FOR_RECIPIENT</c>), only when it looks like one: never its message.</summary>
    private static string? ErrorConstant(JsonObject? body)
    {
        var code = body?["errorCode"]?.GetValueKind() == JsonValueKind.String ? body["errorCode"]!.GetValue<string>() : null;
        return code is { Length: > 0 and <= 64 } && code.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_') ? code : null;
    }

    private static async Task<JsonObject?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var bytes = await ReadLimitedAsync(response, MaxJsonBytes, ct);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The body, or null when it is larger than <paramref name="max"/>.</summary>
    private static async Task<byte[]?> ReadLimitedAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } length && length > max)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var read = await ApiHttp.CopyLimitedAsync(stream, buffer, max + 1, ct);
        return read > max ? null : buffer.ToArray();
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private long Elapsed(long started) => (long)_clock.GetElapsedTime(started).TotalMilliseconds;
}
