using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Mail;
using Verso.Application.Mailboxes;
using Verso.Mailboxes;

namespace Verso.Api.Tests;

/// <summary>Stands in for a mailbox reader: remembers the settings it was given and answers as told. Never opens a mailbox.</summary>
internal sealed class RecordingMailboxReader(string provider) : IMailboxReader
{
    public string Provider { get; } = provider;
    public List<MailboxSettings> Seen { get; } = [];
    public MailboxProbeResult Result { get; set; } = MailboxProbeResult.Success(7);

    public Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct)
    {
        Seen.Add(settings);
        return Task.FromResult(Result);
    }

    public Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct) => throw new MailboxException("mailbox.unreachable");
}

/// <summary>
/// Mailbox connections managed in the app (ADR 0024): administrators only, write-only encrypted secret, audited without values, tested by the Worker
/// (here always a fake reader: no mailbox is ever opened).
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class MailboxConnectionApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Secret = "imap-secret-not-real-0123";
    private const string ImapHost = "imap.private-host.example";
    private readonly HttpClient _client = fixture.Factory.CreateClient();

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"mbx-{Guid.NewGuid():N}"[..20];

    private static object ImapBody(string key, string? secret = Secret, string server = ImapHost, string security = "tls") =>
        new { key, name = "Mailbox " + key, provider = "imap", address = "accounts@private-bank.example", server, port = 0, security, userName = "svc-verso", timeoutSeconds = 15, secret };

    private async Task<JsonElement> CreateAsync(object body)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/mailbox-connections", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class NoJobs : IMailboxConnectionTestJobs
    {
        public void Enqueue(Guid testId) { }
    }

    private sealed class Admin : ICurrentUser
    {
        public string Id => "admin";
        public string Name => "Admin";
        public IReadOnlyCollection<string> Roles => [];
    }

    private async Task<Guid> RequestTestAsync(Guid connectionId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var service = new MailboxConnectionTests(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), new Admin(), TimeProvider.System, new NoJobs());
        var result = await service.RequestAsync(connectionId, CancellationToken.None);
        Assert.True(result.IsSuccess);
        return result.Value!.Id;
    }

    private MailboxConnectionTestRunner Runner(IServiceScope scope, IMailboxReader reader, MailboxConnectionOptions? options = null, ISecretProtector? protector = null) =>
        new(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), protector ?? fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
            new MailboxReaders([reader]), options ?? new MailboxConnectionOptions(), TimeProvider.System);

    [Fact]
    public async Task Create_stores_the_secret_encrypted_and_never_returns_it()
    {
        var key = UniqueKey();
        var created = await CreateAsync(ImapBody(key));

        Assert.True(created.GetProperty("hasSecret").GetBoolean());
        Assert.False(created.GetProperty("allowReading").GetBoolean()); // off until an administrator switches it on
        Assert.Equal(993, MailboxProviders.EffectivePort("imap", "tls", created.GetProperty("port").GetInt32()));
        Assert.DoesNotContain(Secret, created.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, await _client.GetStringAsync("/api/v1/mailbox-connections"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("none")]
    public async Task Plain_text_connections_are_refused(string security)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/mailbox-connections", ImapBody(UniqueKey(), security: security));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("security", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bad host")]
    [InlineData("imap.example.com;evil")]
    [InlineData("https://imap.example.com")]
    public async Task A_server_that_could_change_what_is_connected_to_is_refused(string server)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/mailbox-connections", ImapBody(UniqueKey(), server: server));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Microsoft365_needs_guid_ids_and_Gmail_needs_a_service_account_key()
    {
        var m365 = await _client.PostAsJsonAsync("/api/v1/mailbox-connections",
            new { key = UniqueKey(), name = "M365", provider = "microsoft-365", address = "a@private-bank.example", tenantId = "not-a-guid", clientId = "x", secret = "s" });
        Assert.Equal(HttpStatusCode.BadRequest, m365.StatusCode);

        var gmail = await _client.PostAsJsonAsync("/api/v1/mailbox-connections",
            new { key = UniqueKey(), name = "Gmail", provider = "gmail", address = "a@private-bank.example", secret = "not json" });
        Assert.Equal(HttpStatusCode.BadRequest, gmail.StatusCode);

        var ews = await _client.PostAsJsonAsync("/api/v1/mailbox-connections", new { key = UniqueKey(), name = "EWS", provider = "ews", address = "a@private-bank.example" });
        Assert.Equal(HttpStatusCode.BadRequest, ews.StatusCode); // EWS is deliberately not supported
    }

    [Fact]
    public async Task EveryChange_IsAudited_WithoutAnyValue()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(ImapBody(key))).GetProperty("id").GetGuid();
        await _client.PutAsJsonAsync($"/api/v1/mailbox-connections/{id}", ImapBody(key, secret: "second-secret-not-real", server: "imap2.private-host.example"));
        await _client.PutAsJsonAsync($"/api/v1/mailbox-connections/{id}", new { name = "Mailbox " + key, address = "accounts@private-bank.example", server = "imap2.private-host.example", security = "tls", userName = "svc-verso", allowReading = true });
        await _client.PostAsync($"/api/v1/mailbox-connections/{id}/deactivate", null);

        var audit = await _client.GetStringAsync($"/api/v1/audit?entityType=MailboxConnection&entityId={id}");

        foreach (var action in new[] { "MailboxConnectionCreated", "MailboxConnectionUpdated", "MailboxConnectionSecretChanged", "MailboxConnectionReadingChanged", "MailboxConnectionDeactivated" })
        {
            Assert.Contains(action, audit, StringComparison.Ordinal);
        }

        foreach (var value in new[] { Secret, "second-secret-not-real", ImapHost, "imap2.private-host.example", "private-bank.example", "svc-verso" })
        {
            Assert.DoesNotContain(value, audit, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_Worker_decrypts_the_secret_and_records_a_successful_test()
    {
        var created = await CreateAsync(ImapBody(UniqueKey()));
        var testId = await RequestTestAsync(created.GetProperty("id").GetGuid());
        var reader = new RecordingMailboxReader("imap");

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await Runner(scope, reader).RunAsync(testId, CancellationToken.None);
        }

        var seen = Assert.Single(reader.Seen);
        Assert.Equal(Secret, seen.Secret); // decrypted in memory, in the Worker only
        Assert.Equal(ImapHost, seen.Server);
        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/mailbox-connections/tests/{testId}");
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(7, done.GetProperty("folderCount").GetInt32());
        Assert.DoesNotContain(Secret, done.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ImapHost, done.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_probe_is_a_failed_test_with_Versos_own_wording()
    {
        var created = await CreateAsync(ImapBody(UniqueKey()));
        var testId = await RequestTestAsync(created.GetProperty("id").GetGuid());
        var reader = new RecordingMailboxReader("imap") { Result = MailboxProbeResult.Failure("mailbox.login_failed") };

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await Runner(scope, reader).RunAsync(testId, CancellationToken.None);
        }

        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/mailbox-connections/tests/{testId}");
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("mailbox.login_failed", done.GetProperty("code").GetString());
        Assert.Equal(MailboxProbeMessages.For("mailbox.login_failed"), done.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_server_outside_AllowedServers_is_not_contacted()
    {
        var created = await CreateAsync(ImapBody(UniqueKey()));
        var testId = await RequestTestAsync(created.GetProperty("id").GetGuid());
        var reader = new RecordingMailboxReader("imap");

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await Runner(scope, reader, new MailboxConnectionOptions { AllowedServers = ["imap.other.example"] }).RunAsync(testId, CancellationToken.None);
        }

        Assert.Empty(reader.Seen);
        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/mailbox-connections/tests/{testId}");
        Assert.Equal("mailbox.server_not_allowed", done.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_provider_with_no_reader_fails_the_test()
    {
        var created = await CreateAsync(ImapBody(UniqueKey()));
        var testId = await RequestTestAsync(created.GetProperty("id").GetGuid());

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await Runner(scope, new RecordingMailboxReader("pop3")).RunAsync(testId, CancellationToken.None);
        }

        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/mailbox-connections/tests/{testId}");
        Assert.Equal("mailbox.provider_unavailable", done.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_inactive_connection_cannot_be_tested_and_duplicates_conflict()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(ImapBody(key))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync("/api/v1/mailbox-connections", ImapBody(key))).StatusCode);

        await _client.PostAsync($"/api/v1/mailbox-connections/{id}/deactivate", null);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/api/v1/mailbox-connections/{id}/tests", null)).StatusCode);
    }

    [Fact]
    public async Task Only_administrators_use_the_endpoints_and_authors_see_the_options_without_details()
    {
        var created = await CreateAsync(ImapBody(UniqueKey()));
        foreach (var user in new[] { "dev.viewer", "dev.template-author", "dev.workflow-author", "dev.auditor", "dev.operator" })
        {
            using var other = fixture.Factory.CreateClientAs(user);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("/api/v1/mailbox-connections")).StatusCode);
        }

        using var anonymous = fixture.Factory.CreateClientAs(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/mailbox-connection-options")).StatusCode);
        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var options = await author.GetStringAsync("/api/v1/mailbox-connection-options");
        Assert.Contains(created.GetProperty("key").GetString()!, options, StringComparison.Ordinal);
        foreach (var hidden in new[] { ImapHost, "private-bank.example", "svc-verso", Secret })
        {
            Assert.DoesNotContain(hidden, options, StringComparison.Ordinal);
        }
    }
}

/// <summary>The Microsoft 365 and Gmail readers against a fake HTTP handler (nothing leaves the machine), and the shape of the Gmail JWT.</summary>
public sealed class HttpMailboxReaderTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return answer(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static readonly string TenantId = Guid.NewGuid().ToString();
    private static readonly string ClientId = Guid.NewGuid().ToString();

    private static MailboxSettings M365(string secret = "client-secret") =>
        new("microsoft-365", "accounts@private-bank.example", "", 0, "tls", "", TenantId, ClientId, secret, TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Graph_gets_a_token_then_lists_the_folders_of_the_mailbox_only()
    {
        var handler = new FakeHandler(r => r.RequestUri!.Host == "login.microsoftonline.com"
            ? Json(HttpStatusCode.OK, """{"access_token":"tok"}""")
            : Json(HttpStatusCode.OK, """{"value":[{"id":"1"},{"id":"2"},{"id":"3"}]}"""));

        var result = await new GraphMailboxReader(() => handler).ProbeAsync(M365(), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(3, result.FolderCount);
        Assert.Equal(2, handler.Requests.Count);
        Assert.StartsWith($"https://login.microsoftonline.com/{TenantId}/oauth2/v2.0/token", handler.Requests[0].Url, StringComparison.Ordinal);
        Assert.Contains("client_secret=client-secret", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method); // reading only
        Assert.StartsWith("https://graph.microsoft.com/v1.0/users/accounts%40private-bank.example/mailFolders", handler.Requests[1].Url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "mailbox.login_failed")]
    [InlineData(HttpStatusCode.Unauthorized, "mailbox.login_failed")]
    public async Task Graph_maps_a_rejected_token_request(HttpStatusCode status, string code)
    {
        var handler = new FakeHandler(_ => Json(status, """{"error":"invalid_client","error_description":"AADSTS7000215 for tenant xyz"}"""));

        var result = await new GraphMailboxReader(() => handler).ProbeAsync(M365(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(code, result.Code);
        Assert.DoesNotContain("AADSTS", result.Message, StringComparison.Ordinal); // never the provider's text
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "mailbox.access_denied")]
    [InlineData(HttpStatusCode.NotFound, "mailbox.not_found")]
    public async Task Graph_maps_the_mailbox_answer(HttpStatusCode status, string code)
    {
        var handler = new FakeHandler(r => r.RequestUri!.Host == "login.microsoftonline.com" ? Json(HttpStatusCode.OK, """{"access_token":"tok"}""") : Json(status, "{}"));

        var result = await new GraphMailboxReader(() => handler).ProbeAsync(M365(), CancellationToken.None);

        Assert.Equal(code, result.Code);
    }

    [Fact]
    public async Task Graph_never_sends_a_request_without_a_secret()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, "{}"));

        var result = await new GraphMailboxReader(() => handler).ProbeAsync(M365(secret: ""), CancellationToken.None);

        Assert.Equal("mailbox.login_failed", result.Code);
        Assert.Empty(handler.Requests);
    }

    private static string ServiceAccountKey()
    {
        using var rsa = RSA.Create(2048);
        return JsonSerializer.Serialize(new { type = "service_account", client_email = "verso@project.iam.gserviceaccount.com", private_key = rsa.ExportPkcs8PrivateKeyPem(), token_uri = "https://evil.example/token" });
    }

    private static MailboxSettings Gmail(string secret) =>
        new("gmail", "accounts@private-bank.example", "", 0, "tls", "", "", "", secret, TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Gmail_signs_a_jwt_for_the_user_and_ignores_the_keys_own_token_address()
    {
        var handler = new FakeHandler(r => r.RequestUri!.Host == "oauth2.googleapis.com"
            ? Json(HttpStatusCode.OK, """{"access_token":"tok"}""")
            : Json(HttpStatusCode.OK, """{"labels":[{"id":"INBOX"},{"id":"SENT"}]}"""));

        var result = await new GmailMailboxReader(() => handler).ProbeAsync(Gmail(ServiceAccountKey()), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(2, result.FolderCount);
        Assert.Equal("https://oauth2.googleapis.com/token", handler.Requests[0].Url); // never the key's token_uri
        Assert.Equal("https://gmail.googleapis.com/gmail/v1/users/me/labels", handler.Requests[1].Url);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        var assertion = Uri.UnescapeDataString(handler.Requests[0].Body.Split("assertion=")[1]).Split('.');
        Assert.Equal(3, assertion.Length);
        var claims = JsonDocument.Parse(Convert.FromBase64String(assertion[1].Replace('-', '+').Replace('_', '/').PadRight((assertion[1].Length + 3) / 4 * 4, '=')));
        Assert.Equal("accounts@private-bank.example", claims.RootElement.GetProperty("sub").GetString());
        Assert.Equal("https://www.googleapis.com/auth/gmail.modify", claims.RootElement.GetProperty("scope").GetString());
        Assert.Equal("https://oauth2.googleapis.com/token", claims.RootElement.GetProperty("aud").GetString());
    }

    [Fact]
    public async Task Gmail_refuses_a_secret_that_is_not_a_service_account_key_without_calling_anyone()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, "{}"));

        var result = await new GmailMailboxReader(() => handler).ProbeAsync(Gmail("""{"client_email":"a@b.c","private_key":"not a pem"}"""), CancellationToken.None);

        Assert.Equal("mailbox.secret_invalid", result.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Gmail_maps_a_delegation_that_was_not_granted()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.BadRequest, """{"error":"unauthorized_client","error_description":"Client is unauthorized for accounts@private-bank.example"}"""));

        var result = await new GmailMailboxReader(() => handler).ProbeAsync(Gmail(ServiceAccountKey()), CancellationToken.None);

        Assert.Equal("mailbox.access_denied", result.Code);
        Assert.DoesNotContain("private-bank", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_network_failure_is_reported_as_unreachable_and_a_timeout_as_a_timeout()
    {
        var down = new FakeHandler(_ => throw new HttpRequestException("name resolution failed for graph.microsoft.com"));
        Assert.Equal("mailbox.unreachable", (await new GraphMailboxReader(() => down).ProbeAsync(M365(), CancellationToken.None)).Code);

        var slow = new FakeHandler(_ => throw new TaskCanceledException("timed out"));
        Assert.Equal("mailbox.timeout", (await new GraphMailboxReader(() => slow).ProbeAsync(M365(), CancellationToken.None)).Code);
    }
}
