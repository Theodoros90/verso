using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Domain.Connections;
using Verso.Infrastructure.Connections;
using Verso.Infrastructure.Security;

namespace Verso.Api.Tests;

/// <summary>
/// The Deliver via API service and its HTTP sender (ADR 0041): the checks in order (path, connection, hosts, the sending switch, then the secret), one POST
/// to the connection's host with the body, its type, file name and the idempotency key, and the split of failures into "not delivered" (known), "refused as
/// invalid" and "outcome unknown". All HTTP is faked with a message handler: no test touches the network.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ApiDeliveryTests(MigratedDatabaseFixture fixture)
{
    private const string Host = "api.deliver-host.example";
    private const string BaseUrl = $"https://{Host}/v1";
    private const string Secret = "deliver-s3cret-marker";
    private static readonly AesGcmSecretProtector Protector = new(AesGcmSecretProtector.GenerateKey());

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken));
            return await respond(request, cancellationToken);
        }
    }

    private sealed class RecordingSender : IApiDeliverySender
    {
        public List<ApiConnectionSettings> Seen { get; } = [];

        public Task<ApiDeliveryResult> SendAsync(ApiConnectionSettings settings, ApiDeliveryRequest request, CancellationToken ct)
        {
            Seen.Add(settings);
            return Task.FromResult(ApiDeliveryResult.Success(204, null, request.Body.Length, 0, 1));
        }
    }

    private sealed class ThrowingSender : IApiDeliverySender
    {
        public Task<ApiDeliveryResult> SendAsync(ApiConnectionSettings settings, ApiDeliveryRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("boom " + Secret);
    }

    private static readonly ApiConnectionSettings Settings = new(BaseUrl, "/status", ApiAuthTypes.Bearer, "", Secret, "", "", TimeSpan.FromSeconds(5));

    private static ApiDeliveryRequest Request(string key = "k", string path = "/documents", string body = "%PDF-1.7 test", string type = "application/pdf", string? fileName = "INV-1.pdf", int max = 8 * 1024) =>
        new(key, path, Encoding.ASCII.GetBytes(body), type, fileName, "verso-0123456789abcdef0123456789abcdef", max, TimeSpan.FromSeconds(5));

    private static HttpResponseMessage Answer(HttpStatusCode status, string? json = null) =>
        new(status) { Content = json is null ? new ByteArrayContent([]) : new StringContent(json, Encoding.UTF8, "application/json") };

    private static async Task<(ApiDeliveryResult Result, Handler Handler)> SendAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, ApiDeliveryRequest? request = null, ApiConnectionSettings? settings = null)
    {
        var handler = new Handler(respond);
        var result = await new HttpApiDeliverySender(() => handler).SendAsync(settings ?? Settings, request ?? Request(), CancellationToken.None);
        return (result, handler);
    }

    private async Task<string> CreateConnectionAsync(bool allowSending = true, bool allowModifying = false, bool active = true, string? secret = Secret)
    {
        var key = $"dlv-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var connection = ApiConnection.Create(key, "Deliver " + key, BaseUrl, "/status", secret is null ? ApiAuthTypes.None : ApiAuthTypes.Bearer, "", "", "", 15, "tests", now);
        if (secret is not null)
        {
            connection.SetSecret(Protector.Protect(secret, ApiConnectionContexts.For(key)), "tests", now);
        }

        connection.SetAllowSending(allowSending, "tests", now);
        connection.SetAllowModifying(allowModifying, "tests", now);
        if (!active)
        {
            connection.Deactivate("tests", now);
        }

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.ApiConnections.Add(connection);
        await db.SaveChangesAsync(CancellationToken.None);
        return key;
    }

    private async Task<ApiDeliveryResult> RunAsync(ApiDeliveryRequest request, IApiDeliverySender sender, ApiConnectionOptions? options = null, Verso.Application.Mail.ISecretProtector? protector = null)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var service = new ApiDeliveryService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), protector ?? Protector, sender, options ?? new ApiConnectionOptions());
        return await service.RunAsync(request, CancellationToken.None);
    }

    // ---- The service: checks in order, the secret last ----

    [Fact]
    public async Task Service_sends_through_a_connection_that_allows_sending_with_the_secret_decrypted()
    {
        var key = await CreateConnectionAsync();
        var sender = new RecordingSender();

        var result = await RunAsync(Request(key), sender);

        Assert.True(result.Ok);
        Assert.Equal(Secret, Assert.Single(sender.Seen).Secret);
    }

    [Fact]
    public async Task Service_refuses_a_connection_without_the_switch_before_decrypting()
    {
        var key = await CreateConnectionAsync(allowSending: false);
        var sender = new RecordingSender();
        var protector = new CountingProtector(Protector);

        var result = await RunAsync(Request(key), sender, protector: protector);

        Assert.Equal("api.sending_not_allowed", result.Code);
        Assert.False(result.OutcomeUnknown);
        Assert.Empty(sender.Seen);
        Assert.Equal(0, protector.Unprotects);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Service_needs_the_second_switch_for_put_patch_and_delete_before_decrypting(string method)
    {
        var postOnly = await CreateConnectionAsync();
        var sendingOff = await CreateConnectionAsync(allowSending: false, allowModifying: true);
        var both = await CreateConnectionAsync(allowModifying: true);
        var sender = new RecordingSender();
        var protector = new CountingProtector(Protector);

        Assert.Equal("api.modifying_not_allowed", (await RunAsync(Request(postOnly) with { Method = method }, sender, protector: protector)).Code);
        Assert.Equal("api.sending_not_allowed", (await RunAsync(Request(sendingOff) with { Method = method }, sender, protector: protector)).Code);
        Assert.Equal(0, protector.Unprotects);
        Assert.Empty(sender.Seen);
        Assert.True((await RunAsync(Request(postOnly), sender)).Ok); // POST needs only the first
        Assert.True((await RunAsync(Request(both) with { Method = method }, sender)).Ok);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("TRACE")]
    [InlineData("post")]
    public async Task Service_refuses_any_other_method(string method) =>
        Assert.Equal("api.bad_request", (await RunAsync(Request("no-such-connection") with { Method = method }, new RecordingSender())).Code);

    [Fact]
    public async Task Service_refuses_an_inactive_or_unknown_connection_and_a_host_not_allowed()
    {
        var inactive = await CreateConnectionAsync(active: false);
        var allowed = await CreateConnectionAsync();
        var sender = new RecordingSender();

        Assert.Equal("api.connection_unavailable", (await RunAsync(Request(inactive), sender)).Code);
        Assert.Equal("api.connection_unavailable", (await RunAsync(Request("no-such-connection"), sender)).Code);
        Assert.Equal("api.host_not_allowed", (await RunAsync(Request(allowed), sender, new ApiConnectionOptions { AllowedHosts = ["other.example"] })).Code);
        Assert.Empty(sender.Seen);
    }

    [Theory]
    [InlineData("documents")]
    [InlineData("/a/../b")]
    [InlineData("/a?x=1")]
    [InlineData("//evil.example/x")]
    public async Task Service_refuses_a_bad_path_before_reading_the_connection(string path)
    {
        var sender = new RecordingSender();

        var result = await RunAsync(Request("no-such-connection", path: path), sender);

        Assert.Equal("api.bad_request", result.Code);
        Assert.False(result.OutcomeUnknown);
        Assert.Empty(sender.Seen);
    }

    [Fact]
    public async Task Service_refuses_an_unreadable_secret()
    {
        var key = await CreateConnectionAsync();

        var result = await RunAsync(Request(key), new RecordingSender(), protector: new AesGcmSecretProtector(AesGcmSecretProtector.GenerateKey()));

        Assert.Equal("api.secret_unreadable", result.Code);
    }

    [Fact]
    public async Task Service_turns_a_senders_surprise_into_an_unknown_outcome_without_its_text()
    {
        var key = await CreateConnectionAsync();

        var result = await RunAsync(Request(key), new ThrowingSender());

        Assert.Equal("api.outcome_unknown", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.DoesNotContain(Secret, result.ToString(), StringComparison.Ordinal);
    }

    // ---- The sender: one POST, the outcome split ----

    [Fact]
    public async Task Sender_posts_the_body_with_its_type_name_idempotency_key_and_auth()
    {
        var (result, handler) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.Created, """{ "id": "P-1" }""")));

        Assert.True(result.Ok);
        Assert.Equal(201, result.HttpStatus);
        Assert.Equal("P-1", result.Body!.Value.GetProperty("id").GetString());
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/documents", request.RequestUri!.AbsoluteUri);
        Assert.Equal("verso-0123456789abcdef0123456789abcdef", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("application/pdf", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", request.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("INV-1.pdf", request.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Equal("%PDF-1.7 test", Encoding.ASCII.GetString(Assert.Single(handler.Bodies)));
        Assert.Equal(13, result.BytesSent);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task Sender_uses_the_method_with_the_body(string method)
    {
        var (result, handler) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.NoContent)), Request() with { Method = method });

        Assert.True(result.Ok);
        Assert.Equal(method, Assert.Single(handler.Requests).Method.Method);
        Assert.Equal("%PDF-1.7 test", Encoding.ASCII.GetString(Assert.Single(handler.Bodies)));
    }

    [Fact]
    public async Task Sender_sends_no_body_and_no_content_type_when_there_is_none()
    {
        var empty = Request(body: "", type: "", fileName: null);
        var (deleted, delete) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.NoContent)), empty with { Method = "DELETE" });
        var (posted, post) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.NoContent)), empty);

        Assert.True(deleted.Ok);
        Assert.Equal(HttpMethod.Delete, Assert.Single(delete.Requests).Method);
        Assert.Null(delete.Requests[0].Content);
        Assert.Single(delete.Requests[0].Headers.GetValues("Idempotency-Key"));
        Assert.True(posted.Ok);
        Assert.Equal(0, Assert.Single(post.Requests).Content!.Headers.ContentLength); // Content-Length: 0
        Assert.Null(post.Requests[0].Content!.Headers.ContentType);
    }

    [Fact]
    public async Task Sender_keeps_the_multipart_boundary()
    {
        var (_, handler) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.OK)), Request(type: "multipart/form-data; boundary=verso-01ab", fileName: null));

        Assert.Equal("multipart/form-data; boundary=verso-01ab", Assert.Single(handler.Requests).Content!.Headers.ContentType!.ToString());
        Assert.Null(handler.Requests[0].Content!.Headers.ContentDisposition);
    }

    [Theory]
    [InlineData(null, "text/plain")] // not JSON
    [InlineData("""{ "big": "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx" }""", "application/json")] // over the limit
    public async Task Sender_counts_a_2xx_without_a_usable_answer_as_delivered(string? json, string type)
    {
        var (result, _) = await SendAsync(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json ?? "accepted", Encoding.UTF8, type) }),
            Request(max: 100));

        Assert.True(result.Ok);
        Assert.Null(result.Body);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(410)]
    [InlineData(413)]
    [InlineData(415)]
    [InlineData(422)]
    public async Task Sender_reports_an_invalid_request_as_rejected(int status)
    {
        var (result, _) = await SendAsync((_, _) => Task.FromResult(Answer((HttpStatusCode)status)));

        Assert.True(result.Rejected);
        Assert.False(result.OutcomeUnknown);
        Assert.Equal(status, result.HttpStatus);
    }

    [Theory]
    [InlineData(401, "api.unauthorized")]
    [InlineData(403, "api.unauthorized")]
    [InlineData(429, "api.rate_limited")]
    [InlineData(302, "api.redirect_not_followed")]
    [InlineData(418, "api.client_error")]
    public async Task Sender_reports_other_3xx_and_4xx_as_known_not_delivered(int status, string code)
    {
        var (result, _) = await SendAsync((_, _) => Task.FromResult(Answer((HttpStatusCode)status)));

        Assert.Equal(code, result.Code);
        Assert.False(result.OutcomeUnknown);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task Sender_reports_a_5xx_as_an_unknown_outcome(int status)
    {
        var (result, _) = await SendAsync((_, _) => Task.FromResult(Answer((HttpStatusCode)status)));

        Assert.Equal("api.outcome_unknown", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Sender_reports_a_connection_that_could_not_be_opened_as_not_delivered()
    {
        var (unreachable, _) = await SendAsync((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException()));
        var (name, _) = await SendAsync((_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"));
        var (tls, _) = await SendAsync((_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "tls", new AuthenticationException()));
        var (blocked, _) = await SendAsync((_, _) => throw new HttpRequestException("x", new BlockedAddressException()));

        Assert.Equal(("api.unreachable", false), (unreachable.Code, unreachable.OutcomeUnknown));
        Assert.Equal(("api.unreachable", false), (name.Code, name.OutcomeUnknown));
        Assert.Equal(("api.certificate_untrusted", false), (tls.Code, tls.OutcomeUnknown));
        Assert.Equal(("api.blocked_address", false), (blocked.Code, blocked.OutcomeUnknown));
    }

    [Fact]
    public async Task Sender_reports_a_connection_lost_mid_request_or_a_timeout_as_unknown()
    {
        var (lost, _) = await SendAsync((_, _) => throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended"));
        var (io, _) = await SendAsync((_, _) => throw new IOException("reset"));
        var (timeout, _) = await SendAsync(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Answer(HttpStatusCode.OK);
        }, Request() with { Timeout = TimeSpan.FromMilliseconds(200) });

        Assert.True(lost.OutcomeUnknown);
        Assert.True(io.OutcomeUnknown);
        Assert.True(timeout.OutcomeUnknown);
        Assert.Equal("api.outcome_unknown", timeout.Code);
    }

    [Fact]
    public async Task Sender_never_moves_the_host_and_sends_nothing_for_a_bad_address()
    {
        foreach (var path in new[] { "@evil.example/x", "/a?x=1", "/a#b" })
        {
            var (result, handler) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.OK)), Request(path: path));

            Assert.Equal("api.bad_request", result.Code);
            Assert.Empty(handler.Requests);
        }

        // A path that only looks like another host stays on the connection's host.
        var (kept, keptHandler) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.OK)), Request(path: "//evil.example/x"));
        Assert.True(kept.Ok);
        Assert.Equal(Host, Assert.Single(keptHandler.Requests).RequestUri!.Host);
    }

    [Fact]
    public async Task Sender_reports_a_failed_token_as_not_delivered_and_never_posts()
    {
        var oauth = new ApiConnectionSettings(BaseUrl, "/status", ApiAuthTypes.OAuthClientCredentials, "client", Secret, $"https://{Host}/token", "", TimeSpan.FromSeconds(5));

        var (result, handler) = await SendAsync((_, _) => Task.FromResult(Answer(HttpStatusCode.Unauthorized)), settings: oauth);

        Assert.Equal("api.token_failed", result.Code);
        Assert.False(result.OutcomeUnknown);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/documents", StringComparison.Ordinal));
    }

    [Fact]
    public void Requests_and_results_never_print_the_body_or_the_path()
    {
        var text = Request(path: "/customers/C-SECRET/documents", body: "BODY-SECRET").ToString();

        Assert.DoesNotContain("C-SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BODY-SECRET", text, StringComparison.Ordinal);
    }

    private sealed class CountingProtector(Verso.Application.Mail.ISecretProtector inner) : Verso.Application.Mail.ISecretProtector
    {
        public int Unprotects { get; private set; }

        public bool IsConfigured => inner.IsConfigured;

        public string Protect(string secret, string context) => inner.Protect(secret, context);

        public string? Unprotect(string protectedValue, string context)
        {
            Unprotects++;
            return inner.Unprotect(protectedValue, context);
        }
    }
}
