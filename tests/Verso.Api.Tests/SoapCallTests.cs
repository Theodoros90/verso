using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Domain.Connections;
using Verso.Infrastructure.Connections;
using Verso.Infrastructure.Security;

namespace Verso.Api.Tests;

/// <summary>
/// The Call SOAP service checks and HTTP sender (ADR 0082): the sending switch before the secret, the headers of both versions, and what each kind of answer
/// means. All HTTP is faked with a message handler: no test touches the network.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class SoapCallTests(MigratedDatabaseFixture fixture)
{
    private const string Secret = "soap-s3cret-marker";
    private const string Ok = "<Resp xmlns=\"urn:r\"><no>1</no></Resp>";
    private const string FaultXml = "<soap:Fault><faultcode>soap:Server</faultcode><faultstring>No such customer</faultstring></soap:Fault>";
    private static readonly AesGcmSecretProtector Protector = new(AesGcmSecretProtector.GenerateKey());
    private static readonly ApiConnectionSettings Settings = new("https://soap.example/ws", "/x", ApiAuthTypes.Basic, "user", Secret, "", "", TimeSpan.FromSeconds(5));

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Message, byte[] Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, await request.Content!.ReadAsByteArrayAsync(cancellationToken)));
            return await respond(cancellationToken);
        }
    }

    private sealed class RecordingSender : ISoapSender
    {
        public List<ApiConnectionSettings> Seen { get; } = [];
        public bool Throws { get; init; }

        public Task<SoapCallResult> SendAsync(ApiConnectionSettings settings, SoapCallRequest request, CancellationToken ct)
        {
            Seen.Add(settings);
            return Throws ? throw new InvalidOperationException(Secret) : Task.FromResult(SoapCallResult.Success(200, null, 1, 1, 1));
        }
    }

    private sealed class CountingProtector : ISecretProtector
    {
        public int Unprotects { get; private set; }
        public bool IsConfigured => Protector.IsConfigured;
        public string Protect(string secret, string context) => Protector.Protect(secret, context);

        public string? Unprotect(string protectedValue, string context)
        {
            Unprotects++;
            return Protector.Unprotect(protectedValue, context);
        }
    }

    private static SoapCallRequest Request(string version = "1.1", bool changes = false, string key = "k", string action = "urn:Get", int timeoutMs = 5000) =>
        new(key, "/Customers.svc", version, action, Encoding.UTF8.GetBytes("<e/>"), changes, "verso-0123", 4096, TimeSpan.FromMilliseconds(timeoutMs));

    private static HttpResponseMessage Answer(int status, string body, bool envelope = true) => new((HttpStatusCode)status)
    {
        Content = new ByteArrayContent(envelope ? SoapEnvelope.Write("1.1", [], Encoding.UTF8.GetBytes(body)) : Encoding.UTF8.GetBytes(body)),
    };

    private static async Task<(SoapCallResult Result, Handler Handler)> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> respond, SoapCallRequest? request = null)
    {
        var handler = new Handler(respond);
        return (await new HttpSoapSender(() => handler).SendAsync(Settings, request ?? Request(), CancellationToken.None), handler);
    }

    private async Task<string> CreateConnectionAsync(bool allowSending)
    {
        var key = $"soap-{Guid.NewGuid():N}"[..20];
        var connection = ApiConnection.Create(key, key, "https://soap.example/ws", "/x", ApiAuthTypes.Basic, "user", "", "", 15, "tests", DateTimeOffset.UtcNow);
        connection.SetSecret(Protector.Protect(Secret, ApiConnectionContexts.For(key)), "tests", DateTimeOffset.UtcNow);
        connection.SetAllowSending(allowSending, "tests", DateTimeOffset.UtcNow);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.ApiConnections.Add(connection);
        await db.SaveChangesAsync(CancellationToken.None);
        return key;
    }

    private async Task<SoapCallResult> RunAsync(SoapCallRequest request, ISoapSender sender, ISecretProtector? protector = null, ApiConnectionOptions? options = null)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await new SoapCallService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), protector ?? Protector, sender, options ?? new ApiConnectionOptions()).RunAsync(request, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_call_needs_the_sending_switch_before_the_secret_is_decrypted(bool changes)
    {
        var sender = new RecordingSender();
        var protector = new CountingProtector();

        var refused = await RunAsync(Request(changes: changes, key: await CreateConnectionAsync(allowSending: false)), sender, protector);
        Assert.Equal(("api.sending_not_allowed", false), (refused.Code, refused.Retryable));
        Assert.Empty(sender.Seen);
        Assert.Equal(0, protector.Unprotects);

        Assert.True((await RunAsync(Request(changes: changes, key: await CreateConnectionAsync(allowSending: true)), sender, protector)).Ok);
        Assert.Equal(Secret, Assert.Single(sender.Seen).Secret);
    }

    [Fact]
    public async Task The_service_refuses_other_hosts_bad_requests_and_hides_a_senders_surprise()
    {
        var key = await CreateConnectionAsync(allowSending: true);
        var sender = new RecordingSender();
        Assert.Equal("api.host_not_allowed", (await RunAsync(Request(key: key), sender, options: new ApiConnectionOptions { AllowedHosts = ["other.example"] })).Code);
        Assert.Equal("api.bad_request", (await RunAsync(Request(key: key) with { Path = "/a/../b" }, sender)).Code);
        Assert.Equal("api.bad_request", (await RunAsync(Request(key: key, action: "a\"b"), sender)).Code);
        Assert.Equal("api.body_too_large", (await RunAsync(Request(key: key) with { Envelope = new byte[ApiDeliveryService.MaxBodyBytes + 1] }, sender)).Code);
        Assert.Equal("api.connection_unavailable", (await RunAsync(Request(key: "no-such-key"), sender)).Code);
        Assert.Empty(sender.Seen);

        var surprise = await RunAsync(Request(changes: true, key: key), new RecordingSender { Throws = true });
        Assert.Equal(("soap.outcome_unknown", false), (surprise.Code, surprise.Retryable));
    }

    [Fact]
    public async Task Soap11_sends_text_xml_with_a_quoted_action_header()
    {
        var (result, handler) = await SendAsync(_ => Task.FromResult(Answer(200, Ok)));

        Assert.True(result.Ok);
        Assert.Equal("Resp", result.Answer!.Content!.Name.LocalName);
        var (message, body) = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, "https://soap.example/ws/Customers.svc"), (message.Method, message.RequestUri!.AbsoluteUri));
        Assert.Equal("text/xml; charset=utf-8", message.Content!.Headers.ContentType!.ToString());
        Assert.Equal("\"urn:Get\"", Assert.Single(message.Headers.GetValues("SOAPAction")));
        Assert.Equal("verso-0123", Assert.Single(message.Headers.GetValues("Idempotency-Key")));
        Assert.Equal("Basic", message.Headers.Authorization!.Scheme);
        Assert.Equal("<e/>", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task An_empty_action_is_sent_empty_in_11_and_left_out_in_12()
    {
        var (_, v11) = await SendAsync(_ => Task.FromResult(Answer(200, Ok)), Request(action: ""));
        Assert.Equal("\"\"", Assert.Single(v11.Requests[0].Message.Headers.GetValues("SOAPAction")));
        var (_, v12) = await SendAsync(_ => Task.FromResult(Answer(200, Ok)), Request("1.2", action: ""));
        Assert.Equal("application/soap+xml; charset=utf-8", v12.Requests[0].Message.Content!.Headers.ContentType!.ToString());
    }

    [Fact]
    public async Task Soap12_sends_the_action_in_the_content_type()
    {
        var (_, handler) = await SendAsync(_ => Task.FromResult(Answer(200, Ok)), Request("1.2"));
        var message = handler.Requests[0].Message;
        Assert.Equal("application/soap+xml; charset=utf-8; action=\"urn:Get\"", message.Content!.Headers.ContentType!.ToString());
        Assert.False(message.Headers.Contains("SOAPAction"));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(500)]
    public async Task A_fault_is_read_whatever_the_status(int status)
    {
        var (result, _) = await SendAsync(_ => Task.FromResult(Answer(status, FaultXml)));
        Assert.Null(result.Code);
        Assert.Equal(("Server", "No such customer"), (result.Fault!.Code, result.Fault.Reason));
    }

    [Theory]
    [InlineData(200, "<html/>", "soap.answer_invalid", true)]
    [InlineData(200, "", "soap.answer_invalid", true)]
    [InlineData(500, "<html/>", "api.server_error", true)]
    [InlineData(503, "", "api.server_error", true)]
    [InlineData(401, "", "api.unauthorized", false)]
    [InlineData(404, "<html/>", "api.client_error", false)]
    [InlineData(415, "", "api.client_error", false)]
    [InlineData(429, "", "api.rate_limited", false)]
    [InlineData(302, "", "api.redirect_not_followed", false)]
    public async Task Answers_without_an_envelope_are_told_apart(int status, string body, string code, bool mayHaveArrived)
    {
        var (result, handler) = await SendAsync(_ => Task.FromResult(Answer(status, body, envelope: false)));
        Assert.Equal((code, mayHaveArrived, status), (result.Code, result.MayHaveArrived, result.HttpStatus));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_empty_answer_is_a_success_for_a_one_way_change_only()
    {
        Assert.True((await SendAsync(_ => Task.FromResult(Answer(202, "", envelope: false)), Request(changes: true))).Result.Ok);
        Assert.False((await SendAsync(_ => Task.FromResult(Answer(202, "", envelope: false)))).Result.Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_over_the_limit_is_not_a_success(bool declared)
    {
        var large = SoapEnvelope.Write("1.1", [], Encoding.UTF8.GetBytes($"<a>{new string('x', 5000)}</a>"));
        HttpContent content = declared ? new ByteArrayContent(large) : new StreamContent(new Chunked(large));
        var (result, _) = await SendAsync(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        Assert.Equal(("soap.answer_too_large", true), (result.Code, result.MayHaveArrived));
    }

    /// <summary>A body whose length isn't known in advance.</summary>
    private sealed class Chunked(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task Network_trouble_says_whether_the_request_may_have_arrived()
    {
        async Task<(string?, bool)> Of(Func<CancellationToken, Task<HttpResponseMessage>> respond, int timeoutMs = 5000)
        {
            var (result, _) = await SendAsync(respond, Request(timeoutMs: timeoutMs));
            return (result.Code, result.MayHaveArrived);
        }

        Assert.Equal(("api.unreachable", false), await Of(_ => throw new HttpRequestException(HttpRequestError.ConnectionError)));
        Assert.Equal(("api.blocked_address", false), await Of(_ => throw new HttpRequestException("x", new BlockedAddressException())));
        Assert.Equal(("api.unreachable", true), await Of(_ => throw new HttpRequestException(HttpRequestError.ResponseEnded)));
        Assert.Equal(("api.timeout", true), await Of(async ct => { await Task.Delay(Timeout.Infinite, ct); return null!; }, timeoutMs: 50));
    }
}
