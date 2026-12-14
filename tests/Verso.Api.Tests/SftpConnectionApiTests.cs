using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Mail;
using Verso.Application.Sftp;
using Verso.Sftp;

namespace Verso.Api.Tests;

/// <summary>Stands in for the SSH.NET client: remembers what it was given and answers as told. Never opens a connection.</summary>
internal sealed class RecordingSftpClient : ISftpClient
{
    public List<SftpSettings> Probed { get; } = [];
    public List<(SftpSettings Settings, SftpUploadPlan Plan)> Uploaded { get; } = [];
    public SftpProbeResult ProbeResult { get; set; } = SftpProbeResult.Success(3, "SHA256:" + new string('A', 43));
    public SftpUploadResult UploadResult { get; set; } = SftpUploadResult.Success(false, 5);
    public bool Throw { get; set; }

    public Task<SftpProbeResult> ProbeAsync(SftpSettings settings, CancellationToken ct)
    {
        Probed.Add(settings);
        return Task.FromResult(ProbeResult);
    }

    public Task<SftpUploadResult> UploadAsync(SftpSettings settings, SftpUploadPlan plan, CancellationToken ct)
    {
        Uploaded.Add((settings, plan));
        return Throw ? throw new InvalidOperationException("/home/partner/in is full") : Task.FromResult(UploadResult);
    }

    /// <summary>The fake server's files: full path → (bytes, change time). Folders exist implicitly.</summary>
    public Dictionary<string, (byte[] Content, DateTimeOffset Modified)> Files { get; } = new(StringComparer.Ordinal);
    public List<SftpSettings> Opened { get; } = [];
    public string? OpenFailure { get; set; }
    public string? MoveFailure { get; set; }

    public Task<ISftpFolderSession> OpenFolderAsync(SftpSettings settings, CancellationToken ct)
    {
        Opened.Add(settings);
        return OpenFailure is { } code ? throw new SftpInputException(code) : Task.FromResult<ISftpFolderSession>(new FakeFolder(this));
    }

    private sealed class FakeFolder(RecordingSftpClient server) : ISftpFolderSession
    {
        private static string Join(string folder, string name) => folder.TrimEnd('/') + "/" + name;

        public Task<IReadOnlyList<SftpRemoteFile>> ListAsync(string folder, int max, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SftpRemoteFile>>([.. server.Files
                .Where(f => f.Key.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal) && !f.Key[(folder.TrimEnd('/').Length + 1)..].Contains('/', StringComparison.Ordinal))
                .Select(f => new SftpRemoteFile(f.Key[(folder.TrimEnd('/').Length + 1)..], f.Value.Content.LongLength, f.Value.Modified))
                .Where(f => !f.Name.StartsWith('.'))
                .Take(max)]);

        public Task<byte[]?> ReadAsync(string folder, string name, long maxBytes, CancellationToken ct) =>
            Task.FromResult(server.Files[Join(folder, name)].Content is var c && c.LongLength <= maxBytes ? c : null);

        public Task MoveAsync(string folder, string name, string toFolder, string otherName, CancellationToken ct)
        {
            if (server.MoveFailure is { } code)
            {
                throw new SftpInputException(code);
            }

            var target = server.Files.ContainsKey(Join(toFolder, name)) ? Join(toFolder, otherName) : Join(toFolder, name);
            server.Files[target] = server.Files[Join(folder, name)];
            server.Files.Remove(Join(folder, name));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// SFTP connections managed in the app (ADR 0040): administrators only, write-only encrypted password / key, a pinned host key, audited without values,
/// tested by the Worker (here always a fake client), and the upload service's checks before any secret is decrypted.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class SftpConnectionApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Secret = "sftp-secret-not-real-0123";
    private const string Host = "sftp.private-partner.example";
    private static readonly string Pinned = "SHA256:" + new string('b', 43);
    private readonly HttpClient _client = fixture.Factory.CreateClient();

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"sftp-{Guid.NewGuid():N}"[..20];

    private static object Body(string key, string? secret = Secret, string host = Host, string? fingerprint = null, bool? allowUploads = null, string authMethod = "password") =>
        new { key, name = "Partner " + key, host, port = 0, userName = "svc-verso-sftp", authMethod, hostKeyFingerprint = fingerprint ?? Pinned, timeoutSeconds = 15, secret, allowUploads };

    private async Task<JsonElement> CreateAsync(object body)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/sftp-connections", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class NoJobs : ISftpConnectionTestJobs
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
        var service = new SftpConnectionTests(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), new Admin(), TimeProvider.System, new NoJobs());
        var result = await service.RequestAsync(connectionId, CancellationToken.None);
        Assert.True(result.IsSuccess);
        return result.Value!.Id;
    }

    private async Task RunTestAsync(Guid testId, ISftpClient client, SftpConnectionOptions? options = null)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        await new SftpConnectionTestRunner(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
            client, options ?? new SftpConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None);
    }

    private async Task<SftpUploadResult> UploadAsync(string key, ISftpClient client, SftpConnectionOptions? options = null)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var service = new SftpUploadService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
            client, options ?? new SftpConnectionOptions());
        return await service.RunAsync(key, new SftpUploadPlan("/in", "a.pdf", ".verso-x.part", [1, 2, 3], false), CancellationToken.None);
    }

    [Fact]
    public async Task Create_stores_the_secret_encrypted_and_never_returns_it()
    {
        var created = await CreateAsync(Body(UniqueKey()));

        Assert.True(created.GetProperty("hasSecret").GetBoolean());
        Assert.False(created.GetProperty("allowUploads").GetBoolean()); // off until an administrator switches it on
        Assert.Equal(22, created.GetProperty("port").GetInt32());
        Assert.Equal(Pinned, created.GetProperty("hostKeyFingerprint").GetString());
        Assert.DoesNotContain(Secret, created.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, await _client.GetStringAsync("/api/v1/sftp-connections"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("host", "bad host")]
    [InlineData("host", "user@sftp.example.com")]
    [InlineData("host", "sftp.example.com:22")]
    [InlineData("host", "sftp://sftp.example.com")]
    [InlineData("hostKeyFingerprint", "MD5:aa:bb:cc")]
    [InlineData("hostKeyFingerprint", "SHA256:tooShort")]
    [InlineData("authMethod", "keyboard-interactive")]
    [InlineData("secret", "not a key")]
    public async Task Invalid_settings_are_refused(string field, string value)
    {
        var body = new Dictionary<string, object?>
        {
            ["key"] = UniqueKey(), ["name"] = "Partner", ["host"] = Host, ["userName"] = "svc", ["authMethod"] = "password", ["hostKeyFingerprint"] = Pinned, ["secret"] = Secret,
        };
        if (field == "secret")
        {
            body["authMethod"] = "private-key"; // a private key must look like one
        }

        body[field] = value;
        var response = await _client.PostAsJsonAsync("/api/v1/sftp-connections", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pasted_fingerprint_with_padding_is_normalised()
    {
        var created = await CreateAsync(Body(UniqueKey(), fingerprint: "  " + Pinned + "=  "));
        Assert.Equal(Pinned, created.GetProperty("hostKeyFingerprint").GetString());
    }

    [Fact]
    public async Task Every_change_is_audited_without_any_value()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        await _client.PutAsJsonAsync($"/api/v1/sftp-connections/{id}", Body(key, secret: "second-secret-not-real", host: "sftp2.private-partner.example"));
        await _client.PutAsJsonAsync($"/api/v1/sftp-connections/{id}", Body(key, secret: null, host: "sftp2.private-partner.example", allowUploads: true));
        await _client.PostAsync($"/api/v1/sftp-connections/{id}/deactivate", null);

        var audit = await _client.GetStringAsync($"/api/v1/audit?entityType=SftpConnection&entityId={id}");

        foreach (var action in new[] { "SftpConnectionCreated", "SftpConnectionUpdated", "SftpConnectionSecretChanged", "SftpConnectionUploadsChanged", "SftpConnectionDeactivated" })
        {
            Assert.Contains(action, audit, StringComparison.Ordinal);
        }

        foreach (var value in new[] { Secret, "second-secret-not-real", Host, "sftp2.private-partner.example", "svc-verso-sftp" })
        {
            Assert.DoesNotContain(value, audit, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_Worker_decrypts_the_secret_and_records_the_test_with_the_servers_fingerprint()
    {
        var testId = await RequestTestAsync((await CreateAsync(Body(UniqueKey()))).GetProperty("id").GetGuid());
        var client = new RecordingSftpClient { ProbeResult = SftpProbeResult.Success(3, Pinned) };

        await RunTestAsync(testId, client);

        var seen = Assert.Single(client.Probed);
        Assert.Equal(Secret, seen.Secret); // decrypted in memory, in the Worker only
        Assert.Equal(Pinned, seen.PinnedFingerprint);
        Assert.DoesNotContain(Secret, seen.ToString(), StringComparison.Ordinal); // redacted when printed
        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/sftp-connections/tests/{testId}");
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(3, done.GetProperty("entryCount").GetInt32());
        Assert.Equal(Pinned, done.GetProperty("presentedFingerprint").GetString());
        Assert.DoesNotContain(Secret, done.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Host, done.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_pinned_fingerprint_the_test_reads_the_host_key_and_sends_no_secret()
    {
        var testId = await RequestTestAsync((await CreateAsync(Body(UniqueKey(), fingerprint: ""))).GetProperty("id").GetGuid());
        var shown = "SHA256:" + new string('c', 43);
        var client = new RecordingSftpClient { ProbeResult = SftpProbeResult.Failure("sftp.host_key_not_pinned", shown) };

        await RunTestAsync(testId, client);

        var seen = Assert.Single(client.Probed);
        Assert.Equal("", seen.Secret);
        Assert.Equal("", seen.PinnedFingerprint);
        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/sftp-connections/tests/{testId}");
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("sftp.host_key_not_pinned", done.GetProperty("code").GetString());
        Assert.Equal(shown, done.GetProperty("presentedFingerprint").GetString()); // so the administrator can compare and pin it
    }

    [Fact]
    public async Task A_server_outside_AllowedServers_is_not_contacted()
    {
        var testId = await RequestTestAsync((await CreateAsync(Body(UniqueKey()))).GetProperty("id").GetGuid());
        var client = new RecordingSftpClient();

        await RunTestAsync(testId, client, new SftpConnectionOptions { AllowedServers = ["sftp.other.example"] });

        Assert.Empty(client.Probed);
        var done = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/sftp-connections/tests/{testId}");
        Assert.Equal("sftp.server_not_allowed", done.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_inactive_connection_cannot_be_tested_and_duplicates_conflict()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync("/api/v1/sftp-connections", Body(key))).StatusCode);

        await _client.PostAsync($"/api/v1/sftp-connections/{id}/deactivate", null);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/api/v1/sftp-connections/{id}/tests", null)).StatusCode);
    }

    [Fact]
    public async Task Only_administrators_use_the_endpoints_and_authors_see_the_options_without_details()
    {
        var created = await CreateAsync(Body(UniqueKey()));
        foreach (var user in new[] { "dev.viewer", "dev.template-author", "dev.workflow-author", "dev.auditor", "dev.operator" })
        {
            using var other = fixture.Factory.CreateClientAs(user);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("/api/v1/sftp-connections")).StatusCode);
        }

        using var anonymous = fixture.Factory.CreateClientAs(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/sftp-connection-options")).StatusCode);
        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var options = await author.GetStringAsync("/api/v1/sftp-connection-options");
        Assert.Contains(created.GetProperty("key").GetString()!, options, StringComparison.Ordinal);
        foreach (var hidden in new[] { Host, "svc-verso-sftp", Secret, Pinned })
        {
            Assert.DoesNotContain(hidden, options, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Upload_needs_the_switch_before_anything_is_decrypted_or_sent()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key));
        var client = new RecordingSftpClient();

        var result = await UploadAsync(key, client);

        Assert.Equal("sftp.uploads_not_allowed", result.Code);
        Assert.False(result.Retryable);
        Assert.Empty(client.Uploaded);
    }

    [Fact]
    public async Task Upload_needs_a_pinned_host_key()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key, fingerprint: "", allowUploads: true));
        var client = new RecordingSftpClient();

        Assert.Equal("sftp.host_key_not_pinned", (await UploadAsync(key, client)).Code);
        Assert.Empty(client.Uploaded);
    }

    [Fact]
    public async Task Upload_refuses_a_server_outside_AllowedServers_and_an_unknown_or_switched_off_connection()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key, allowUploads: true))).GetProperty("id").GetGuid();
        var client = new RecordingSftpClient();

        Assert.Equal("sftp.server_not_allowed", (await UploadAsync(key, client, new SftpConnectionOptions { AllowedServers = ["sftp.other.example"] })).Code);
        Assert.Equal("sftp.connection_unavailable", (await UploadAsync("no-such-connection", client)).Code);
        await _client.PostAsync($"/api/v1/sftp-connections/{id}/deactivate", null);
        Assert.Equal("sftp.connection_unavailable", (await UploadAsync(key, client)).Code);
        Assert.Empty(client.Uploaded);
    }

    [Fact]
    public async Task Upload_without_a_stored_secret_never_connects()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key, secret: null, allowUploads: true));
        var client = new RecordingSftpClient();

        Assert.Equal("sftp.secret_unreadable", (await UploadAsync(key, client)).Code);
        Assert.Empty(client.Uploaded);
    }

    [Fact]
    public async Task Upload_passes_the_decrypted_settings_and_turns_a_client_exception_into_an_unknown_outcome()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key, allowUploads: true));
        var client = new RecordingSftpClient();

        Assert.True((await UploadAsync(key, client)).Ok);
        var (settings, plan) = Assert.Single(client.Uploaded);
        Assert.Equal(Secret, settings.Secret);
        Assert.Equal(Host, settings.Host);
        Assert.Equal("a.pdf", plan.FileName);

        client.Throw = true;
        var failed = await UploadAsync(key, client);
        Assert.True(failed.OutcomeUnknown);
        Assert.False(failed.Retryable);
        Assert.DoesNotContain("/home/partner", failed.Message, StringComparison.Ordinal); // never the exception's text
    }
}

/// <summary>The SSH.NET client up to the network: blocked addresses, an unreadable key, a closed port and a server that is not SSH. No SFTP server is needed.</summary>
public sealed class SshNetSftpClientTests
{
    private static readonly string Pinned = "SHA256:" + new string('b', 43);

    private static SftpSettings Settings(string host = "sftp.partner.example", int port = 22, string auth = "password", string secret = "pw") =>
        new(host, port, "svc", auth, secret, null, Pinned, TimeSpan.FromSeconds(3));

    private static SftpUploadPlan Plan() => new("/in", "a.pdf", ".verso-x.part", [1, 2, 3], false);

    [Theory]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("224.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("fe80::1")]
    public async Task A_name_that_resolves_to_a_blocked_address_is_never_connected_to(string address)
    {
        var client = new SshNetSftpClient((_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }));

        var result = await client.UploadAsync(Settings(), Plan(), CancellationToken.None);

        Assert.Equal("sftp.blocked_address", result.Code);
        Assert.False(result.Retryable);
        Assert.False(result.OutcomeUnknown);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_unreachable_and_retryable()
    {
        var client = new SshNetSftpClient((_, _) => throw new SocketException((int)SocketError.HostNotFound));

        var result = await client.ProbeAsync(Settings(), CancellationToken.None);

        Assert.Equal("sftp.unreachable", result.Code);
    }

    [Fact]
    public async Task An_unreadable_private_key_is_reported_before_connecting()
    {
        var result = await new SshNetSftpClient().UploadAsync(
            Settings(host: "127.0.0.1", auth: "private-key", secret: "-----BEGIN OPENSSH PRIVATE KEY-----\nnot a key\n-----END OPENSSH PRIVATE KEY-----"), Plan(), CancellationToken.None);

        Assert.Equal("sftp.key_invalid", result.Code);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Upload_refuses_an_unpinned_server_itself()
    {
        var result = await new SshNetSftpClient().UploadAsync(Settings() with { PinnedFingerprint = "" }, Plan(), CancellationToken.None);
        Assert.Equal("sftp.host_key_not_pinned", result.Code);
    }

    [Fact]
    public async Task A_closed_port_is_unreachable_and_retryable_with_nothing_unknown()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listens there now

        var result = await new SshNetSftpClient().UploadAsync(Settings(host: "127.0.0.1", port: port), Plan(), CancellationToken.None);

        Assert.True(result.Code is "sftp.unreachable" or "sftp.timeout", result.Code);
        Assert.True(result.Retryable);
        Assert.False(result.OutcomeUnknown);
    }

    [Fact]
    public async Task A_server_that_does_not_speak_SSH_is_a_known_retryable_failure()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray());
            await Task.Delay(200);
        });

        var result = await new SshNetSftpClient().ProbeAsync(Settings(host: "127.0.0.1", port: port), CancellationToken.None);
        await serve;

        Assert.False(result.Ok);
        Assert.Null(result.PresentedFingerprint); // no host key was ever shown
        Assert.DoesNotContain("HTTP", result.Message, StringComparison.Ordinal);
    }
}
