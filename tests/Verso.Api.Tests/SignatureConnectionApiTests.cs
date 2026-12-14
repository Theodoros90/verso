using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Mail;
using Verso.Application.Signatures;

namespace Verso.Api.Tests;

/// <summary>
/// E-signature connections managed in the app (ADR 0042): administrators only, the private key write-only and encrypted, the sending switch off by default,
/// every change audited without values, tested by the Worker (here a fake DocuSign client), and the send service's checks before the key is decrypted.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class SignatureConnectionApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    /// <summary>Looks like a PEM key to the API (which never parses it). Not a key.</summary>
    internal const string FakeKey = "-----BEGIN RSA PRIVATE KEY-----\nbm90LWEtcmVhbC1rZXktZm9yLXRlc3RzLW9ubHk=\n-----END RSA PRIVATE KEY-----";

    private static readonly string IntegrationKey = "0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0";
    private static readonly string UserId = "11111111-2222-3333-4444-555555555555";
    private static readonly string AccountId = "99999999-8888-7777-6666-555555555555";
    private readonly HttpClient _client = fixture.Factory.CreateClient();

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"ds-{Guid.NewGuid():N}"[..20];

    private static object Body(string key, string? privateKey = FakeKey, string environment = "demo", bool? allowSending = null, bool? clearPrivateKey = null) =>
        new { key, name = "DocuSign " + key, environment, integrationKey = IntegrationKey, userId = UserId, accountId = AccountId, timeoutSeconds = (int?)null,privateKey, clearPrivateKey, allowSending };

    private async Task<JsonElement> CreateAsync(object body)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/signature-connections", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class NoJobs : ISignatureConnectionTestJobs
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
        var service = new SignatureConnectionTests(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), new Admin(), TimeProvider.System, new NoJobs());
        var result = await service.RequestAsync(connectionId, CancellationToken.None);
        Assert.True(result.IsSuccess);
        return result.Value!.Id;
    }

    private async Task RunTestAsync(Guid testId, IDocuSignClient client)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        await new SignatureConnectionTestRunner(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
            client, TimeProvider.System).RunAsync(testId, CancellationToken.None);
    }

    private sealed class RecordingClient : IDocuSignClient
    {
        public List<(DocuSignSettings Settings, EnvelopeDraft Draft)> Sent { get; } = [];
        public bool Throw { get; set; }

        public Task<SignatureProbeResult> ProbeAsync(DocuSignSettings settings, CancellationToken ct) => Task.FromResult(SignatureProbeResult.Success("Verso Demo Account"));

        public Task<SignatureSendResult> SendAsync(DocuSignSettings settings, EnvelopeDraft draft, CancellationToken ct)
        {
            Sent.Add((settings, draft));
            return Throw ? throw new InvalidOperationException("docusign: ap@kestrel-logistics.example") : Task.FromResult(SignatureSendResult.Success(Guid.NewGuid().ToString(), 201, 3));
        }

        public Task<SignatureStatusResult> StatusAsync(DocuSignSettings settings, string envelopeId, CancellationToken ct) => Task.FromResult(SignatureStatusResult.Of("sent"));

        public Task<SignatureDownloadResult> DownloadAsync(DocuSignSettings settings, string envelopeId, int maxBytes, CancellationToken ct) =>
            Task.FromResult(SignatureDownloadResult.Failure("signature.not_found"));
    }

    private static EnvelopeDraft Draft() =>
        new("Please sign", null, "a.pdf", "pdf", Encoding.ASCII.GetBytes("%PDF-1.7"), [new EnvelopeSigner("A", "a@b.example", 1)], 7, null, "verso-" + new string('0', 32));

    private async Task<SignatureSendResult> SendAsync(string key, IDocuSignClient client)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var service = new SignatureService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), client);
        return await service.RunAsync(key, Draft(), CancellationToken.None);
    }

    [Fact]
    public async Task Create_stores_the_key_encrypted_and_never_returns_it()
    {
        var created = await CreateAsync(Body(UniqueKey()));

        Assert.True(created.GetProperty("hasPrivateKey").GetBoolean());
        Assert.False(created.GetProperty("allowSending").GetBoolean()); // off until an administrator switches it on
        Assert.Equal("demo", created.GetProperty("environment").GetString());
        Assert.Equal(30, created.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(Guid.Parse(AccountId), created.GetProperty("accountId").GetGuid());
        Assert.DoesNotContain("PRIVATE KEY", created.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", await _client.GetStringAsync("/api/v1/signature-connections"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("environment", "sandbox")]
    [InlineData("integrationKey", "not-a-guid")]
    [InlineData("userId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("accountId", "")]
    [InlineData("privateKey", "not a key")]
    [InlineData("key", "Bad Key")]
    public async Task Invalid_settings_are_refused(string field, string value)
    {
        var body = new Dictionary<string, object?>
        {
            ["key"] = UniqueKey(), ["name"] = "DocuSign", ["environment"] = "demo", ["integrationKey"] = IntegrationKey, ["userId"] = UserId,
            ["accountId"] = AccountId, ["privateKey"] = FakeKey,
        };
        body[field] = value;

        var response = await _client.PostAsJsonAsync("/api/v1/signature-connections", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_change_is_audited_without_any_value()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        await _client.PutAsJsonAsync($"/api/v1/signature-connections/{id}", Body(key, environment: "production"));
        await _client.PutAsJsonAsync($"/api/v1/signature-connections/{id}", Body(key, privateKey: null, environment: "production", allowSending: true));
        await _client.PostAsync(new Uri($"/api/v1/signature-connections/{id}/deactivate", UriKind.Relative), null);
        await _client.PostAsync(new Uri($"/api/v1/signature-connections/{id}/activate", UriKind.Relative), null);

        var audit = await _client.GetStringAsync($"/api/v1/audit?entityType=SignatureConnection&entityId={id}");

        foreach (var action in new[] { "SignatureConnectionCreated", "SignatureConnectionUpdated", "SignatureConnectionSecretChanged", "SignatureConnectionSendingChanged", "SignatureConnectionDeactivated", "SignatureConnectionActivated" })
        {
            Assert.Contains(action, audit, StringComparison.Ordinal);
        }

        foreach (var value in new[] { "PRIVATE KEY", IntegrationKey, UserId, AccountId })
        {
            Assert.DoesNotContain(value, audit, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Clearing_the_key_leaves_a_connection_that_never_signs_in()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key, allowSending: true))).GetProperty("id").GetGuid();

        var cleared = await (await _client.PutAsJsonAsync($"/api/v1/signature-connections/{id}", Body(key, privateKey: null, allowSending: true, clearPrivateKey: true)))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(cleared.GetProperty("hasPrivateKey").GetBoolean());
        var client = new RecordingClient();
        Assert.Equal("signature.secret_unreadable", (await SendAsync(key, client)).Code);
        Assert.Empty(client.Sent);
    }

    [Fact]
    public async Task The_Worker_decrypts_the_key_and_records_the_account_name()
    {
        var testId = await RequestTestAsync((await CreateAsync(Body(UniqueKey()))).GetProperty("id").GetGuid());

        await RunTestAsync(testId, new RecordingClient());

        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/signature-connections/tests/{testId}");
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("Verso Demo Account", done.GetProperty("accountName").GetString());
        Assert.DoesNotContain("PRIVATE KEY", done.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_inactive_connection_cannot_be_tested_and_duplicates_conflict()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync("/api/v1/signature-connections", Body(key))).StatusCode);

        await _client.PostAsync(new Uri($"/api/v1/signature-connections/{id}/deactivate", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync(new Uri($"/api/v1/signature-connections/{id}/tests", UriKind.Relative), null)).StatusCode);
    }

    [Fact]
    public async Task Only_administrators_use_the_endpoints_and_authors_see_the_options_without_details()
    {
        var created = await CreateAsync(Body(UniqueKey(), allowSending: true));
        foreach (var user in new[] { "dev.viewer", "dev.template-author", "dev.workflow-author", "dev.auditor", "dev.operator" })
        {
            using var other = fixture.Factory.CreateClientAs(user);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(new Uri("/api/v1/signature-connections", UriKind.Relative))).StatusCode);
        }

        using var anonymous = fixture.Factory.CreateClientAs(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(new Uri("/api/v1/signature-connection-options", UriKind.Relative))).StatusCode);
        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var options = await author.GetFromJsonAsync<JsonElement>("/api/v1/signature-connection-options");
        var option = options.EnumerateArray().Single(o => o.GetProperty("key").GetString() == created.GetProperty("key").GetString());
        Assert.True(option.GetProperty("allowsSending").GetBoolean());
        Assert.Equal(["key", "name", "allowsSending"], option.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Sending_needs_the_switch_before_the_key_is_decrypted_or_anything_sent()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key));
        var client = new RecordingClient();

        var result = await SendAsync(key, client);

        Assert.Equal("signature.sending_not_allowed", result.Code);
        Assert.False(result.OutcomeUnknown);
        Assert.Empty(client.Sent);
    }

    [Fact]
    public async Task Sending_refuses_an_unknown_or_switched_off_connection()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key, allowSending: true))).GetProperty("id").GetGuid();
        var client = new RecordingClient();

        Assert.Equal("signature.connection_unavailable", (await SendAsync("no-such-connection", client)).Code);
        await _client.PostAsync(new Uri($"/api/v1/signature-connections/{id}/deactivate", UriKind.Relative), null);
        Assert.Equal("signature.connection_unavailable", (await SendAsync(key, client)).Code);
        Assert.Empty(client.Sent);
    }

    [Fact]
    public async Task Sending_passes_the_decrypted_settings_and_turns_a_client_exception_into_an_unknown_outcome()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key, allowSending: true));
        var client = new RecordingClient();

        Assert.True((await SendAsync(key, client)).Ok);
        var (settings, _) = Assert.Single(client.Sent);
        Assert.Equal(FakeKey, settings.PrivateKeyPem);
        Assert.Equal(Guid.Parse(AccountId), settings.AccountId);
        Assert.Equal("account-d.docusign.com", settings.AuthHost);
        Assert.DoesNotContain("PRIVATE KEY", settings.ToString(), StringComparison.Ordinal); // redacted when printed

        client.Throw = true;
        var failed = await SendAsync(key, client);
        Assert.True(failed.OutcomeUnknown);
        Assert.DoesNotContain("kestrel", failed.Message, StringComparison.Ordinal);
    }
}
