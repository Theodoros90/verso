using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentFTP;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application;
using Verso.Application.Ftps;
using Verso.Application.Mail;
using Verso.Application.Sftp;
using Verso.Application.Workflows;
using Verso.Domain.Executions;
using Verso.Ftp;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>Stands in for the FluentFTP client: remembers what it was given and answers as told. Never opens a connection.</summary>
internal sealed class RecordingFtpsClient : IFtpsClient
{
    public List<FtpsSettings> Probed { get; } = [];
    public FtpsProbeResult ProbeResult { get; set; } = FtpsProbeResult.Success(3, new string('A', 64), true);

    /// <summary>The fake server's files: full path → (bytes, change time). Folders exist implicitly.</summary>
    public Dictionary<string, (byte[] Content, DateTimeOffset Modified)> Files { get; } = new(StringComparer.Ordinal);
    public List<FtpsSettings> Opened { get; } = [];
    public string? OpenFailure { get; set; }
    public string? MoveFailure { get; set; }
    public List<(FtpsSettings Settings, SftpUploadPlan Plan)> Uploaded { get; } = [];
    public Exception? UploadThrows { get; set; }

    public Task<FtpsUploadResult> UploadAsync(FtpsSettings settings, SftpUploadPlan plan, CancellationToken ct)
    {
        Uploaded.Add((settings, plan));
        return UploadThrows is null ? Task.FromResult(FtpsUploadResult.Success(false, 5)) : throw UploadThrows;
    }

    public Task<FtpsProbeResult> ProbeAsync(FtpsSettings settings, CancellationToken ct)
    {
        Probed.Add(settings);
        return Task.FromResult(ProbeResult);
    }

    public Task<ISftpFolderSession> OpenFolderAsync(FtpsSettings settings, CancellationToken ct)
    {
        Opened.Add(settings);
        return OpenFailure is { } code ? throw new SftpInputException(code) : Task.FromResult<ISftpFolderSession>(new FakeFolder(this));
    }

    private sealed class FakeFolder(RecordingFtpsClient server) : ISftpFolderSession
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
/// FTPS connections and the FTPS folder input (ADR 0064): administrators only, a write-only encrypted password, TLS only, audited without values,
/// tested by the Worker (here always a fake client); the Worker's poll against a fake server. Synthetic data only; no server is ever contacted.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class FtpsTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Password = "ftps-password-not-real-0123";
    private const string Host = "ftps.private-partner.example";
    private static readonly DateTimeOffset Old = DateTimeOffset.UtcNow.AddMinutes(-30);
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"ftps-{Guid.NewGuid():N}"[..20];

    private static object Body(string key, string? password = Password, string encryption = "explicit", string? thumbprint = null, bool? allowReading = null, int port = 0, bool? allowUploads = null) =>
        new { key, name = "Partner " + key, host = Host, port, userName = "svc-verso-ftps", encryption, certificateThumbprint = thumbprint, timeoutSeconds = 15, password, allowReading, allowUploads };

    private async Task<JsonElement> CreateAsync(object body)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/ftps-connections", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<List<string>> AuditAsync(string action, string contains) =>
        Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(contains)).Select(a => a.Details ?? "").ToListAsync());

    private sealed class NoJobs : IFtpsConnectionTestJobs
    {
        public void Enqueue(Guid testId) { }
    }

    private sealed class Admin : ICurrentUser
    {
        public string Id => "admin";
        public string Name => "Admin";
        public IReadOnlyCollection<string> Roles => [];
    }

    private async Task<JsonElement> RunTestAsync(Guid connectionId, RecordingFtpsClient server, FtpsConnectionOptions? options = null)
    {
        Guid testId;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var request = await new FtpsConnectionTests(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), new Admin(), TimeProvider.System, new NoJobs())
                .RequestAsync(connectionId, CancellationToken.None);
            Assert.True(request.IsSuccess);
            testId = request.Value!.Id;
        }

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await new FtpsConnectionTestRunner(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
                server, options ?? new FtpsConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None);
        }

        return await _client.GetFromJsonAsync<JsonElement>($"/api/v1/ftps-connections/tests/{testId}");
    }

    // ---- Connections -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_connection_keeps_its_password_encrypted_and_never_returns_or_audits_it()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key, thumbprint: "ab:cd " + new string('e', 60)));

        Assert.True(created.GetProperty("hasPassword").GetBoolean());
        Assert.False(created.GetProperty("allowReading").GetBoolean()); // off unless an administrator switches it on
        Assert.Equal(21, created.GetProperty("port").GetInt32());
        Assert.Equal("ABCD" + new string('E', 60), created.GetProperty("certificateThumbprint").GetString()); // normalised
        Assert.DoesNotContain(Password, created.GetRawText(), StringComparison.Ordinal);

        var stored = await Kit.WithDbAsync(db => db.FtpsConnections.AsNoTracking().SingleAsync(c => c.Key == key));
        Assert.NotNull(stored.PasswordProtected);
        Assert.DoesNotContain(Password, stored.PasswordProtected!, StringComparison.Ordinal);
        var audits = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Details!.Contains(key)).Select(a => a.Details ?? "").ToListAsync());
        Assert.NotEmpty(audits);
        Assert.All(audits, d => Assert.DoesNotContain(Password, d, StringComparison.Ordinal));
        Assert.All(audits, d => Assert.DoesNotContain(Host, d, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Implicit_tls_defaults_to_port_990_and_plain_ftp_is_refused()
    {
        var implicitTls = await CreateAsync(Body(UniqueKey(), encryption: "implicit"));
        Assert.Equal(990, implicitTls.GetProperty("port").GetInt32());

        using var plain = await _client.PostAsJsonAsync("/api/v1/ftps-connections", Body(UniqueKey(), encryption: "none"));
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        Assert.Contains("encryption", await plain.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var badThumbprint = await _client.PostAsJsonAsync("/api/v1/ftps-connections", Body(UniqueKey(), thumbprint: "SHA256:abc"));
        Assert.Equal(HttpStatusCode.BadRequest, badThumbprint.StatusCode);
    }

    [Fact]
    public async Task The_reading_switch_is_audited_when_changed_and_listed_in_the_options_without_the_host()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key));
        using var update = await _client.PutAsJsonAsync($"/api/v1/ftps-connections/{created.GetProperty("id").GetGuid()}",
            new { name = "Partner", host = Host, userName = "svc-verso-ftps", encryption = "explicit", allowReading = true });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.True((await update.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasPassword").GetBoolean()); // a missing password keeps the stored one

        using var options = await _client.GetAsync(new Uri("/api/v1/ftps-connection-options", UriKind.Relative));
        var text = await options.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Host, text, StringComparison.Ordinal);
        var option = JsonDocument.Parse(text).RootElement.EnumerateArray().Single(o => o.GetProperty("key").GetString() == key);
        Assert.True(option.GetProperty("allowsReading").GetBoolean());
        Assert.Single(await AuditAsync(FtpsConnectionService.Actions.ReadingChanged, key));
    }

    [Fact]
    public async Task Test_connection_decrypts_the_password_in_the_Worker_and_reports_the_presented_certificate()
    {
        var created = await CreateAsync(Body(UniqueKey()));
        var server = new RecordingFtpsClient { ProbeResult = FtpsProbeResult.Failure("ftps.certificate_untrusted", new string('9', 64), false) };

        var test = await RunTestAsync(created.GetProperty("id").GetGuid(), server);

        var probed = Assert.Single(server.Probed);
        Assert.Equal((Password, Host, "explicit"), (probed.Password, probed.Host, probed.Encryption));
        Assert.DoesNotContain(Password, probed.ToString(), StringComparison.Ordinal);
        Assert.Equal("Failed", test.GetProperty("status").GetString());
        Assert.Equal("ftps.certificate_untrusted", test.GetProperty("code").GetString());
        Assert.Equal(new string('9', 64), test.GetProperty("presentedThumbprint").GetString());
        Assert.False(test.GetProperty("certificateTrusted").GetBoolean());
    }

    [Fact]
    public async Task Test_connection_never_connects_to_a_server_outside_the_allowed_list_or_without_a_password()
    {
        var allowed = new FtpsConnectionOptions { AllowedServers = ["other.example"] };
        var created = await CreateAsync(Body(UniqueKey()));
        var server = new RecordingFtpsClient();
        Assert.Equal("ftps.server_not_allowed", (await RunTestAsync(created.GetProperty("id").GetGuid(), server, allowed)).GetProperty("code").GetString());

        var noPassword = await CreateAsync(Body(UniqueKey(), password: null));
        Assert.Equal("ftps.secret_unreadable", (await RunTestAsync(noPassword.GetProperty("id").GetGuid(), server)).GetProperty("code").GetString());
        Assert.Empty(server.Probed);
    }

    [Fact]
    public async Task Only_administrators_manage_connections()
    {
        foreach (var user in new[] { "dev.viewer", "dev.workflow-author", "dev.auditor", "dev.operator" })
        {
            using var other = fixture.Factory.CreateClientAs(user);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(new Uri("/api/v1/ftps-connections", UriKind.Relative))).StatusCode);
        }

        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        Assert.Equal(HttpStatusCode.OK, (await author.GetAsync(new Uri("/api/v1/ftps-connection-options", UriKind.Relative))).StatusCode);
    }

    // ---- Uploads (ADR 0080) --------------------------------------------------------------------------------------------------------------------

    private async Task<FtpsUploadResult> UploadAsync(string connection, RecordingFtpsClient server, FtpsConnectionOptions? options = null)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await new FtpsUploadService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
            server, options ?? new FtpsConnectionOptions()).RunAsync(connection, new SftpUploadPlan("/in", "a.pdf", ".verso-x.part", [1], false), CancellationToken.None);
    }

    [Fact]
    public async Task The_upload_switch_is_off_by_default_separate_from_reading_audited_and_kept_when_left_out()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key, allowReading: true));
        Assert.False(created.GetProperty("allowUploads").GetBoolean());
        Assert.Empty(await AuditAsync(FtpsConnectionService.Actions.UploadsChanged, key));

        async Task<JsonElement> UpdateAsync(bool? allowUploads)
        {
            using var response = await _client.PutAsJsonAsync($"/api/v1/ftps-connections/{created.GetProperty("id").GetGuid()}",
                new { name = "Partner", host = Host, userName = "svc-verso-ftps", encryption = "explicit", allowUploads });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Assert.True((await UpdateAsync(true)).GetProperty("allowUploads").GetBoolean());
        var kept = await UpdateAsync(null);
        Assert.True(kept.GetProperty("allowUploads").GetBoolean());
        Assert.True(kept.GetProperty("allowReading").GetBoolean());
        Assert.Contains("\"allowUploads\":true", Assert.Single(await AuditAsync(FtpsConnectionService.Actions.UploadsChanged, key)), StringComparison.Ordinal);

        var options = await _client.GetFromJsonAsync<JsonElement>("/api/v1/ftps-connection-options");
        Assert.True(options.EnumerateArray().Single(o => o.GetProperty("key").GetString() == key).GetProperty("allowsUploads").GetBoolean());
    }

    [Fact]
    public async Task An_upload_is_checked_before_anything_connects()
    {
        var server = new RecordingFtpsClient();
        async Task<string> KeyAsync(bool? allowUploads = true, string? password = Password) =>
            (await CreateAsync(Body(UniqueKey(), password: password, allowUploads: allowUploads, allowReading: true))).GetProperty("key").GetString()!;

        Assert.Equal("ftps.connection_unavailable", (await UploadAsync("no-such-connection", server)).Code);
        Assert.Equal("ftps.uploads_not_allowed", (await UploadAsync(await KeyAsync(allowUploads: null), server)).Code); // the reading switch is not enough
        Assert.Equal("ftps.server_not_allowed", (await UploadAsync(await KeyAsync(), server, new FtpsConnectionOptions { AllowedServers = ["other.example"] })).Code);
        Assert.Equal("ftps.secret_unreadable", (await UploadAsync(await KeyAsync(password: null), server)).Code);
        Assert.Empty(server.Uploaded);

        Assert.True((await UploadAsync(await KeyAsync(), server)).Ok);
        Assert.Equal((Password, Host), (Assert.Single(server.Uploaded).Settings.Password, server.Uploaded[0].Settings.Host));

        server.UploadThrows = new InvalidOperationException("server said /secret/path");
        var surprise = await UploadAsync(await KeyAsync(), server);
        Assert.True(surprise.OutcomeUnknown);
        Assert.DoesNotContain("/secret", surprise.Message, StringComparison.Ordinal);
    }

    // ---- The FTPS folder input ---------------------------------------------------------------------------------------------------------------

    private static JsonObject Trigger(string connection, string pattern = "") => new()
    {
        ["id"] = "trigger", ["type"] = NodeCatalog.FtpsFolder, ["title"] = "FTPS folder", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["connection"] = connection, ["folder"] = "/inbound", ["pattern"] = pattern, ["poll"] = "every-minute",
            ["processedFolder"] = "/inbound/processed", ["failedFolder"] = "/inbound/failed",
        },
    };

    private async Task<SftpPassResult> PollAsync(RecordingFtpsClient server)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var polling = new FtpsFolderPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), server,
            new FtpsConnectionOptions(), new FtpsInputOptions(), _jobs, TimeProvider.System, NullLoggerFactory.Instance);
        return await polling.RunOnceAsync(CancellationToken.None);
    }

    private Task<int> MakeDueAsync(string workflowKey) => Kit.WithDbAsync(db =>
        db.FtpsWatches.Where(w => w.WorkflowKey == workflowKey).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastPollAt, DateTimeOffset.UtcNow.AddHours(-2))));

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        Kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task New_files_start_one_run_each_and_move_to_the_processed_or_failed_folder()
    {
        var connection = (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingFtpsClient();
        server.Files["/inbound/invoice-1.json"] = (Utf8(ExecutionTestKit.Sample.ToJsonString()), Old);
        server.Files["/inbound/batch.csv"] = (Utf8("number,total\nINV-9,10\n"), Old.AddMinutes(1));
        server.Files["/inbound/scan.pdf"] = (Utf8("%PDF-1.7 synthetic"), Old);
        server.Files["/inbound/still-writing.json"] = (Utf8("{}"), DateTimeOffset.UtcNow); // too new: left for a later poll

        var result = await PollAsync(server);

        Assert.Equal((2, 1), (result.Started, result.Rejected));
        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(FtpsInputUser.ActorId, r.SubmittedBy));
        Assert.All(runs, r => Assert.StartsWith(FtpsFolderPolling.RunKeyPrefix, r.IdempotencyKey, StringComparison.Ordinal));
        Assert.Equal(
            ["/inbound/failed/scan.pdf", "/inbound/processed/batch.csv", "/inbound/processed/invoice-1.json", "/inbound/still-writing.json"],
            server.Files.Keys.Order(StringComparer.Ordinal));
        var rejected = Assert.Single(await AuditAsync(FtpsFolderPolling.Actions.FileRejected, workflowKey));
        Assert.Contains("file.unsupported_type", rejected, StringComparison.Ordinal);
        Assert.DoesNotContain("scan.pdf", rejected, StringComparison.Ordinal);
        Assert.Single(await AuditAsync(FtpsFolderPolling.Actions.FilesReceived, workflowKey));
        Assert.Contains(server.Opened, s => s.Password == Password); // other tests' FTPS workflows share the database: one session each
    }

    [Fact]
    public async Task A_zip_set_to_unpack_starts_one_run_per_file_inside()
    {
        // ADR 0072: the FTPS input shares the SFTP input's settings and ZIP handling.
        var connection = (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;
        var trigger = Trigger(connection);
        trigger["config"]!["zip"] = "unpack";
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: trigger);
        var server = new RecordingFtpsClient();
        server.Files["/inbound/batch.zip"] = (SftpFolderInputTests.Zip(("a.json", Utf8(ExecutionTestKit.Sample.ToJsonString())), ("b.csv", Utf8("number,total\nINV-9,10\n"))), Old);

        var result = await PollAsync(server);

        Assert.Equal(2, result.Started);
        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.StartsWith(FtpsFolderPolling.RunKeyPrefix, r.IdempotencyKey, StringComparison.Ordinal));
        Assert.True(server.Files.ContainsKey("/inbound/processed/batch.zip"));
        Assert.Single(await AuditAsync(Application.Ingestion.ZipInput.UnpackedAction, workflowKey));
    }

    [Fact]
    public async Task A_file_whose_move_failed_is_moved_on_the_next_poll_without_a_second_run()
    {
        var connection = (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, "*.json"));
        var server = new RecordingFtpsClient { MoveFailure = "ftps.permission_denied" };
        server.Files["/inbound/invoice.json"] = (Utf8(ExecutionTestKit.Sample.ToJsonString()), Old);

        Assert.Equal(1, (await PollAsync(server)).Started);
        server.MoveFailure = null;
        await MakeDueAsync(workflowKey);
        Assert.Equal(0, (await PollAsync(server)).Started);

        Assert.Single(await RunsAsync(workflowKey));
        Assert.True(server.Files.ContainsKey("/inbound/processed/invoice.json"));
    }

    [Fact]
    public async Task Without_the_reading_switch_nothing_connects_and_the_outage_is_audited_once()
    {
        var connection = (await CreateAsync(Body(UniqueKey(), allowReading: false))).GetProperty("key").GetString()!;
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingFtpsClient();
        server.Files["/inbound/invoice.json"] = (Utf8(ExecutionTestKit.Sample.ToJsonString()), Old);

        Assert.Equal(1, (await PollAsync(server)).Failed);
        await MakeDueAsync(workflowKey);
        await PollAsync(server);

        Assert.Empty(server.Opened);
        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Contains("ftps.reading_not_allowed", Assert.Single(await AuditAsync(FtpsFolderPolling.Actions.PollFailed, workflowKey)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_certificate_fails_the_poll_with_its_code()
    {
        var connection = (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingFtpsClient { OpenFailure = "ftps.certificate_mismatch" };

        await PollAsync(server);

        Assert.Equal("ftps.certificate_mismatch", await Kit.WithDbAsync(db => db.FtpsWatches.Where(w => w.WorkflowKey == workflowKey).Select(w => w.LastCode).SingleAsync()));
        Assert.Empty(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task Publishing_records_the_folders_read_in_the_audit_and_a_step_without_folders_is_refused()
    {
        var connection = (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;
        _ = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, "*.xml"));
        var published = Assert.Single(await AuditAsync(WorkflowService.Actions.Published, connection)); // the connection key is unique to this test
        using (var details = JsonDocument.Parse(published))
        {
            var read = Assert.Single(details.RootElement.GetProperty("ftpsReads").EnumerateArray());
            Assert.Equal((connection, "/inbound", "*.xml"), (read.GetProperty("connection").GetString(), read.GetProperty("folder").GetString(), read.GetProperty("pattern").GetString()));
        }

        var same = Trigger(connection);
        same["config"]!["processedFolder"] = "/inbound";
        await Assert.ThrowsAnyAsync<Exception>(() => Kit.PublishInvoiceWorkflowAsync(trigger: same)); // files would be read again
    }

    // ---- The FluentFTP client, without a network ---------------------------------------------------------------------------------------------

    private static FtpsSettings Settings(string encryption = "explicit", string host = "ftps.example.test") =>
        new(host, 21, "svc", "not-a-password", encryption, "", TimeSpan.FromSeconds(5));

    [Fact]
    public void The_client_always_uses_tls_on_control_and_data_and_passive_mode_to_the_same_address()
    {
        var config = FluentFtpsClient.Config(Settings(), IPAddress.Parse("192.0.2.10"));

        Assert.Equal(FtpEncryptionMode.Explicit, config.EncryptionMode);
        Assert.True(config.DataConnectionEncryption);
        Assert.False(config.EncryptAuthenticationOnly);
        Assert.False(config.ValidateAnyCertificate);
        Assert.Equal(System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, config.SslProtocols);
        Assert.Equal(FtpDataConnectionType.PASVEX, config.DataConnectionType);
        Assert.False(config.LogPassword);
        Assert.Equal(FtpEncryptionMode.Implicit, FluentFtpsClient.Config(Settings("implicit"), IPAddress.Parse("192.0.2.10")).EncryptionMode);
        Assert.Equal(FtpDataConnectionType.EPSV, FluentFtpsClient.Config(Settings(), IPAddress.Parse("2001:db8::1")).DataConnectionType);
    }

    [Theory]
    [InlineData("169.254.169.254", "explicit", "ftps.blocked_address")]
    [InlineData("224.0.0.1", "explicit", "ftps.blocked_address")]
    [InlineData("192.0.2.10", "none", "ftps.tls_not_available")]
    public async Task The_client_refuses_blocked_addresses_and_plain_ftp_before_any_traffic(string address, string encryption, string code)
    {
        var client = new FluentFtpsClient((_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }));

        var result = await client.ProbeAsync(Settings(encryption, "partner.example.test"), CancellationToken.None);

        Assert.Equal(code, result.Code);
        Assert.Null(result.PresentedThumbprint);
    }
}
