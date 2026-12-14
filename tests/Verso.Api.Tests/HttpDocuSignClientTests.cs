using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verso.Application.Signatures;
using Verso.Infrastructure.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// The DocuSign client (ADR 0042) up to the wire: the JWT grant (RS256, the fixed sign-in host, verified with the public key), the account's address from
/// userinfo (only https://*.docusign.net), the envelope request, and the split of answers into sent / refused as invalid / not sent / unknown. All HTTP is
/// faked with a message handler: no test touches the network or DocuSign.
/// </summary>
public sealed class HttpDocuSignClientTests : IDisposable
{
    private static readonly Guid IntegrationKey = Guid.Parse("0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0");
    private static readonly Guid UserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid AccountId = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private const string EnvelopeId = "4f1c2a9e-0b7d-4e55-9a31-2c6f0e8d1b42";
    private readonly RSA _rsa = RSA.Create(2048);

    public void Dispose() => _rsa.Dispose();

    private DocuSignSettings Settings(string environment = "demo") =>
        new(environment, IntegrationKey, UserId, AccountId, _rsa.ExportRSAPrivateKeyPem(), TimeSpan.FromSeconds(5));

    private static EnvelopeDraft Draft(string? anchor = null) => new(
        "Please sign INV-1", "Hello", "INV-1.pdf", "pdf", Encoding.ASCII.GetBytes("%PDF-1.7 doc"),
        [new EnvelopeSigner("Kestrel Logistics Ltd", "ap@kestrel-logistics.example", 1), new EnvelopeSigner("b@c.example", "b@c.example", 2)], 7, anchor,
        "verso-0123456789abcdef0123456789abcdef");

    private sealed class Handler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string Body, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString()));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string UserInfo(string baseUri = "https://demo.docusign.net", string? accountId = null) =>
        $$"""{ "sub": "x", "accounts": [ { "account_id": "{{accountId ?? AccountId.ToString()}}", "account_name": "Verso Demo Account", "base_uri": "{{baseUri}}", "is_default": true } ] }""";

    /// <summary>A DocuSign that signs in and then answers <paramref name="api"/> for calls to the account's address.</summary>
    private static Handler DocuSign(Func<HttpRequestMessage, string, HttpResponseMessage> api, string? userInfo = null) => new((request, body) => request.RequestUri!.AbsolutePath switch
    {
        "/oauth/token" => Json(HttpStatusCode.OK, """{ "access_token": "tok-123", "token_type": "Bearer", "expires_in": 3600 }"""),
        "/oauth/userinfo" => Json(HttpStatusCode.OK, userInfo ?? UserInfo()),
        _ => api(request, body),
    });

    [Fact]
    public void The_assertion_is_an_RS256_jwt_for_the_environments_sign_in_host_that_the_public_key_verifies()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        var jwt = HttpDocuSignClient.CreateAssertion(Settings("production"), now)!;

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - (s.Length % 4)) % 4));
        using var header = JsonDocument.Parse(Decode(parts[0]));
        Assert.Equal("RS256", header.RootElement.GetProperty("alg").GetString());
        using var payload = JsonDocument.Parse(Decode(parts[1]));
        var p = payload.RootElement;
        Assert.Equal(IntegrationKey.ToString(), p.GetProperty("iss").GetString());
        Assert.Equal(UserId.ToString(), p.GetProperty("sub").GetString());
        Assert.Equal("account.docusign.com", p.GetProperty("aud").GetString());
        Assert.Equal(1_800_000_000, p.GetProperty("iat").GetInt64());
        Assert.Equal(1_800_003_600, p.GetProperty("exp").GetInt64());
        Assert.Equal("signature impersonation", p.GetProperty("scope").GetString());
        Assert.True(_rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.Equal("account-d.docusign.com", Settings("demo").AuthHost);
    }

    [Fact]
    public void A_key_that_is_not_a_private_rsa_key_of_2048_bits_gives_no_assertion()
    {
        using var small = RSA.Create(1024);
        Assert.Null(HttpDocuSignClient.CreateAssertion(Settings() with { PrivateKeyPem = "-----BEGIN RSA PRIVATE KEY-----\nnope\n-----END RSA PRIVATE KEY-----" }, DateTimeOffset.UtcNow));
        Assert.Null(HttpDocuSignClient.CreateAssertion(Settings() with { PrivateKeyPem = small.ExportRSAPrivateKeyPem() }, DateTimeOffset.UtcNow));
        Assert.Null(HttpDocuSignClient.CreateAssertion(Settings() with { PrivateKeyPem = _rsa.ExportRSAPublicKeyPem() }, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void The_envelope_has_the_document_the_signers_in_order_the_expiry_and_the_hidden_request_key()
    {
        using var envelope = JsonDocument.Parse(HttpDocuSignClient.EnvelopeJson(Draft(anchor: "/sn{n}/")));
        var e = envelope.RootElement;

        Assert.Equal("sent", e.GetProperty("status").GetString());
        Assert.Equal("Please sign INV-1", e.GetProperty("emailSubject").GetString());
        Assert.Equal("Hello", e.GetProperty("emailBlurb").GetString());
        var document = Assert.Single(e.GetProperty("documents").EnumerateArray());
        Assert.Equal("pdf", document.GetProperty("fileExtension").GetString());
        Assert.Equal("%PDF-1.7 doc", Encoding.ASCII.GetString(document.GetProperty("documentBase64").GetBytesFromBase64()));
        var signers = e.GetProperty("recipients").GetProperty("signers").EnumerateArray().ToList();
        Assert.Equal(["1", "2"], signers.Select(s => s.GetProperty("routingOrder").GetString()));
        Assert.Equal("/sn2/", signers[1].GetProperty("tabs").GetProperty("signHereTabs")[0].GetProperty("anchorString").GetString());
        Assert.Equal("7", e.GetProperty("notification").GetProperty("expirations").GetProperty("expireAfter").GetString());
        var field = Assert.Single(e.GetProperty("customFields").GetProperty("textCustomFields").EnumerateArray());
        Assert.Equal("verso-request", field.GetProperty("name").GetString());
        Assert.Equal("verso-0123456789abcdef0123456789abcdef", field.GetProperty("value").GetString());
        Assert.Equal("false", field.GetProperty("show").GetString());

        using var plain = JsonDocument.Parse(HttpDocuSignClient.EnvelopeJson(Draft() with { Message = null }));
        Assert.False(plain.RootElement.TryGetProperty("emailBlurb", out _));
        Assert.False(plain.RootElement.GetProperty("recipients").GetProperty("signers")[0].TryGetProperty("tabs", out _));
    }

    [Fact]
    public async Task Send_signs_in_then_posts_one_envelope_to_the_accounts_address()
    {
        var handler = DocuSign((_, _) => Json(HttpStatusCode.Created, $$"""{ "envelopeId": "{{EnvelopeId}}", "status": "sent" }"""));

        var result = await new HttpDocuSignClient(() => handler).SendAsync(Settings(), Draft(), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(EnvelopeId, result.EnvelopeId);
        Assert.Equal(3, handler.Requests.Count);
        var token = handler.Requests[0];
        Assert.Equal("https://account-d.docusign.com/oauth/token", token.Uri.ToString());
        Assert.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer", token.Body, StringComparison.Ordinal);
        var post = handler.Requests[2];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal($"https://demo.docusign.net/restapi/v2.1/accounts/{AccountId}/envelopes", post.Uri.ToString());
        Assert.Equal("Bearer tok-123", post.Auth);
    }

    [Fact]
    public async Task The_token_is_reused_until_it_nears_expiry()
    {
        var handler = DocuSign((_, _) => Json(HttpStatusCode.OK, """{ "status": "sent" }"""));
        var client = new HttpDocuSignClient(() => handler);

        await client.StatusAsync(Settings(), EnvelopeId, CancellationToken.None);
        await client.StatusAsync(Settings(), EnvelopeId, CancellationToken.None);

        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/oauth/token");
    }

    [Fact]
    public async Task Consent_not_granted_is_its_own_code_and_nothing_is_sent()
    {
        var handler = new Handler((_, _) => Json(HttpStatusCode.BadRequest, """{ "error": "consent_required" }"""));

        var result = await new HttpDocuSignClient(() => handler).SendAsync(Settings(), Draft(), CancellationToken.None);

        Assert.Equal("signature.consent_required", result.Code);
        Assert.False(result.OutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("https://demo.docusign.net", "00000000-1111-2222-3333-444444444444")] // not this user's account
    [InlineData("https://evil.example.net", null)] // an address that is not DocuSign's
    [InlineData("http://demo.docusign.net", null)]
    public async Task An_account_that_is_not_there_or_not_on_docusign_net_is_never_called(string baseUri, string? accountId)
    {
        var handler = DocuSign((_, _) => Json(HttpStatusCode.Created, "{}"), UserInfo(baseUri, accountId));

        var result = await new HttpDocuSignClient(() => handler).ProbeAsync(Settings(), CancellationToken.None);

        Assert.Equal("signature.account_not_found", result.Code);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task The_probe_reports_the_account_name()
    {
        var result = await new HttpDocuSignClient(() => DocuSign((_, _) => Json(HttpStatusCode.OK, "{}"))).ProbeAsync(Settings(), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("Verso Demo Account", result.AccountName);
    }

    [Fact]
    public async Task A_400_is_refused_as_invalid_with_the_error_constant_but_never_the_message()
    {
        var handler = DocuSign((_, _) => Json(HttpStatusCode.BadRequest, """{ "errorCode": "INVALID_EMAIL_ADDRESS_FOR_RECIPIENT", "message": "ap@kestrel-logistics.example is invalid" }"""));

        var result = await new HttpDocuSignClient(() => handler).SendAsync(Settings(), Draft(), CancellationToken.None);

        Assert.True(result.Rejected);
        Assert.Equal("INVALID_EMAIL_ADDRESS_FOR_RECIPIENT", result.ErrorCode);
        Assert.DoesNotContain("kestrel", result.Message!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_server_error_after_the_post_is_an_unknown_outcome(HttpStatusCode status)
    {
        var result = await new HttpDocuSignClient(() => DocuSign((_, _) => Json(status, "{}"))).SendAsync(Settings(), Draft(), CancellationToken.None);

        Assert.True(result.OutcomeUnknown);
        Assert.Equal("signature.outcome_unknown", result.Code);
    }

    [Fact]
    public async Task A_created_answer_without_an_envelope_id_is_an_unknown_outcome()
    {
        var result = await new HttpDocuSignClient(() => DocuSign((_, _) => Json(HttpStatusCode.Created, """{ "envelopeId": "not-a-guid" }"""))).SendAsync(Settings(), Draft(), CancellationToken.None);

        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task A_401_or_429_is_known_not_sent()
    {
        Assert.Equal("signature.unauthorized", (await new HttpDocuSignClient(() => DocuSign((_, _) => Json(HttpStatusCode.Unauthorized, "{}"))).SendAsync(Settings(), Draft(), CancellationToken.None)).Code);
        var limited = await new HttpDocuSignClient(() => DocuSign((_, _) => Json(HttpStatusCode.TooManyRequests, "{}"))).SendAsync(Settings(), Draft(), CancellationToken.None);
        Assert.Equal("signature.rate_limited", limited.Code);
        Assert.False(limited.OutcomeUnknown);
    }

    [Fact]
    public async Task A_sign_in_that_cant_reach_docusign_is_known_not_sent()
    {
        var handler = new Handler((_, _) => throw new HttpRequestException("no route", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostUnreachable)));

        var result = await new HttpDocuSignClient(() => handler).SendAsync(Settings(), Draft(), CancellationToken.None);

        Assert.False(result.OutcomeUnknown);
        Assert.Equal("signature.unreachable", result.Code);
    }

    [Theory]
    [InlineData("""{ "status": "completed" }""", null, "completed")]
    [InlineData("""{ "status": "Declined" }""", null, "declined")]
    [InlineData("""{ "status": "s e n t" }""", "signature.bad_answer", null)]
    public async Task Status_reads_the_envelopes_status_in_lower_case(string answer, string? code, string? status)
    {
        var handler = DocuSign((_, _) => Json(HttpStatusCode.OK, answer));

        var result = await new HttpDocuSignClient(() => handler).StatusAsync(Settings(), EnvelopeId, CancellationToken.None);

        Assert.Equal(code, result.Code);
        Assert.Equal(status, result.Status);
        Assert.Equal($"https://demo.docusign.net/restapi/v2.1/accounts/{AccountId}/envelopes/{EnvelopeId}", handler.Requests[^1].Uri.ToString());
    }

    [Fact]
    public async Task Status_of_an_id_that_is_not_an_envelope_id_never_calls()
    {
        var handler = DocuSign((_, _) => Json(HttpStatusCode.OK, "{}"));
        Assert.Equal("signature.not_found", (await new HttpDocuSignClient(() => handler).StatusAsync(Settings(), "../../users", CancellationToken.None)).Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Download_takes_only_a_pdf_within_the_limit()
    {
        HttpResponseMessage Pdf(string text) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(text)) };

        var ok = await new HttpDocuSignClient(() => DocuSign((_, _) => Pdf("%PDF-1.7 signed"))).DownloadAsync(Settings(), EnvelopeId, 1024, CancellationToken.None);
        Assert.Equal("%PDF-1.7 signed", Encoding.ASCII.GetString(ok.Content!));

        var html = await new HttpDocuSignClient(() => DocuSign((_, _) => Pdf("<html>login</html>"))).DownloadAsync(Settings(), EnvelopeId, 1024, CancellationToken.None);
        Assert.Equal("signature.bad_answer", html.Code);

        var large = await new HttpDocuSignClient(() => DocuSign((_, _) => Pdf("%PDF-" + new string('x', 2000)))).DownloadAsync(Settings(), EnvelopeId, 1024, CancellationToken.None);
        Assert.Equal("signature.document_too_large", large.Code);
    }
}
