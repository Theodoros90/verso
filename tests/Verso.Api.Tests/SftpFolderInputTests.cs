using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Mail;
using Verso.Application.Sftp;
using Verso.Domain.Executions;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The SFTP folder input (ADR 0044): the Worker's poll against a fake SFTP server, the runs it starts, the files it moves, and the checks before it
/// signs in. Synthetic files only; no server is ever contacted.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class SftpFolderInputTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private static readonly string Pinned = "SHA256:" + new string('c', 43);
    private static readonly DateTimeOffset Old = DateTimeOffset.UtcNow.AddMinutes(-30);
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private async Task<string> CreateConnectionAsync(bool allowReading = true, string? fingerprint = null)
    {
        var key = $"sftp-{Guid.NewGuid():N}"[..20];
        using var response = await _client.PostAsJsonAsync("/api/v1/sftp-connections",
            new { key, name = "Partner " + key, host = "sftp.partner.example", userName = "svc-verso", authMethod = "password", hostKeyFingerprint = fingerprint ?? Pinned, secret = "not-a-real-password", allowReading });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return key;
    }

    private static JsonObject Trigger(string connection, string pattern = "", string? zip = null, string? zipBadEntries = null, string? archiveFormats = null)
    {
        var config = new JsonObject
        {
            ["connection"] = connection, ["folder"] = "/inbound", ["pattern"] = pattern, ["poll"] = "every-minute",
            ["processedFolder"] = "/inbound/processed", ["failedFolder"] = "/inbound/failed",
        };
        if (zip is not null)
        {
            config["zip"] = zip;
        }

        if (zipBadEntries is not null)
        {
            config["zipBadEntries"] = zipBadEntries;
        }

        if (archiveFormats is not null)
        {
            config["archiveFormats"] = archiveFormats;
        }

        return new JsonObject
        {
            ["id"] = "trigger", ["type"] = "sftp-folder", ["title"] = "SFTP folder", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 }, ["config"] = config,
        };
    }

    internal static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private async Task<SftpPassResult> PollAsync(RecordingSftpClient server)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var polling = new SftpFolderPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), server,
            new SftpConnectionOptions(), new SftpInputOptions(), _jobs, TimeProvider.System, NullLoggerFactory.Instance,
            fixture.Factory.Services.GetRequiredService<Application.Ingestion.IArchiveReader>()); // the API's registration (ADR 0072 addendum 1)
        return await polling.RunOnceAsync(CancellationToken.None);
    }

    /// <summary>Makes the workflow's next poll due now (instead of moving the clock forward, which would date audit entries in the future).</summary>
    private Task<int> MakeDueAsync(string workflowKey) => Kit.WithDbAsync(db =>
        db.SftpWatches.Where(w => w.WorkflowKey == workflowKey).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastPollAt, DateTimeOffset.UtcNow.AddHours(-2))));

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        Kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<List<string>> AuditAsync(string action, string workflowKey) =>
        Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(workflowKey)).Select(a => a.Details ?? "").ToListAsync());

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task New_files_start_one_run_each_and_move_to_the_processed_or_failed_folder()
    {
        var connection = await CreateConnectionAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingSftpClient();
        var invoice = ExecutionTestKit.Sample.ToJsonString();
        server.Files["/inbound/invoice-1.json"] = (Utf8(invoice), Old);
        server.Files["/inbound/batch.xml"] = ([0xEF, 0xBB, 0xBF, .. Utf8("  <invoice><number>INV-9</number></invoice>\n")], Old.AddMinutes(1));
        server.Files["/inbound/scan.pdf"] = (Utf8("%PDF-1.7 synthetic"), Old);
        server.Files["/inbound/list.json"] = (Utf8("[1, 2]"), Old);
        server.Files["/inbound/still-writing.json"] = (Utf8(invoice), DateTimeOffset.UtcNow); // too new: left for a later poll
        server.Files["/inbound/.partial.json"] = (Utf8(invoice), Old); // hidden: never listed

        var result = await PollAsync(server);

        Assert.Equal(2, result.Started);
        Assert.Equal(2, result.Rejected);
        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(SftpInputUser.ActorId, r.SubmittedBy));
        Assert.All(runs, r => Assert.StartsWith(SftpFolderPolling.RunKeyPrefix, r.IdempotencyKey, StringComparison.Ordinal));
        using (var json = JsonDocument.Parse(runs.Single(r => !r.InputPayload.Contains("\"content\"", StringComparison.Ordinal)).InputPayload))
        {
            Assert.Equal("INV-2026-003901", json.RootElement.GetProperty("invoice").GetProperty("number").GetString()); // a JSON file is the data
        }

        using (var xml = JsonDocument.Parse(runs.Single(r => r.InputPayload.Contains("\"content\"", StringComparison.Ordinal)).InputPayload))
        {
            Assert.Equal("<invoice><number>INV-9</number></invoice>", xml.RootElement.GetProperty("content").GetString()); // XML as text for a Parse step
        }

        Assert.Equal(
            ["/inbound/.partial.json", "/inbound/failed/list.json", "/inbound/failed/scan.pdf", "/inbound/processed/batch.xml", "/inbound/processed/invoice-1.json", "/inbound/still-writing.json"],
            server.Files.Keys.Order(StringComparer.Ordinal));
        var rejected = await AuditAsync(SftpFolderPolling.Actions.FileRejected, workflowKey);
        Assert.Equal(2, rejected.Count);
        Assert.Contains(rejected, d => d.Contains("file.unsupported_type", StringComparison.Ordinal));
        Assert.Contains(rejected, d => d.Contains("file.invalid_json", StringComparison.Ordinal));
        Assert.All(rejected, d => Assert.DoesNotContain("scan.pdf", d, StringComparison.Ordinal)); // no file names in the audit
        Assert.Single(await AuditAsync(SftpFolderPolling.Actions.FilesReceived, workflowKey));
        Assert.Equal(Pinned, Assert.Single(server.Opened).PinnedFingerprint);
    }

    /// <summary>ADR 0095: two SFTP folder inputs of one workflow read two folders; two that read the same folder start one run per file.</summary>
    [Fact]
    public async Task Two_inputs_each_read_their_folder_and_share_a_common_one()
    {
        var connection = await CreateConnectionAsync();
        JsonObject Input(string id, string folder)
        {
            var step = ExecutionTestKit.As(Trigger(connection), id);
            step["config"]!["folder"] = folder;
            return step;
        }

        var apart = await Kit.PublishWithInputsAsync(Input("north", "/north"), Input("south", "/south"));
        var server = new RecordingSftpClient();
        var invoice = Utf8(ExecutionTestKit.Sample.ToJsonString());
        server.Files["/north/a.json"] = (invoice, Old);
        server.Files["/south/a.json"] = (invoice, Old);
        await PollAsync(server);

        Assert.Equal(["north", "south"], (await Kit.StartsAsync(apart, "sftp-folder")).Select(s => s.NodeId));
        Assert.Equal(2, await Kit.WithDbAsync(db => db.SftpWatches.CountAsync(w => w.WorkflowKey == apart)));

        var common = await Kit.PublishWithInputsAsync(Input("one", "/common"), Input("two", "/common"));
        server.Files["/common/b.json"] = (invoice, Old);
        await PollAsync(server);
        await MakeDueAsync(common);
        await PollAsync(server);

        Assert.Single(await RunsAsync(common));
        Assert.DoesNotContain("/common/b.json", server.Files.Keys);
    }

    [Fact]
    public async Task A_zip_starts_one_run_per_file_inside_and_moves_once_even_after_a_failed_move()
    {
        // ADR 0072.
        var connection = await CreateConnectionAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, zip: "unpack"));
        var server = new RecordingSftpClient { MoveFailure = "sftp.permission_denied" };
        var second = ExecutionTestKit.Sample.DeepClone().AsObject();
        second["invoice"]!["number"] = "INV-ZIP-2";
        server.Files["/inbound/batch.zip"] = (Zip(("2026/one.json", Utf8(ExecutionTestKit.Sample.ToJsonString())), ("two.json", Utf8(second.ToJsonString())),
            ("__MACOSX/._one.json", Utf8("junk"))), Old);

        var first = await PollAsync(server);

        Assert.Equal(2, first.Started);
        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.StartsWith(SftpFolderPolling.RunKeyPrefix, r.IdempotencyKey, StringComparison.Ordinal));
        var zipFields = runs.Select(r => JsonNode.Parse(r.InputPayload)!["zip"]!).OrderBy(z => (int)z["number"]!).ToList();
        Assert.Equal(["one.json", "two.json"], zipFields.Select(z => (string)z["entry"]!));
        Assert.All(zipFields, z => Assert.Equal("batch.zip", (string)z["name"]!));
        Assert.True(server.Files.ContainsKey("/inbound/batch.zip")); // the move failed

        server.MoveFailure = null;
        await MakeDueAsync(workflowKey);
        await PollAsync(server);

        Assert.Equal(2, (await RunsAsync(workflowKey)).Count); // the same runs, found by their keys
        Assert.True(server.Files.ContainsKey("/inbound/processed/batch.zip"));
        var unpacked = await AuditAsync(Application.Ingestion.ZipInput.UnpackedAction, workflowKey);
        Assert.NotEmpty(unpacked);
        Assert.All(unpacked, d => Assert.DoesNotContain("one.json", d, StringComparison.Ordinal)); // counts and hashes, never names
    }

    [Fact]
    public async Task A_zip_is_refused_by_default_and_when_a_file_inside_is_refused()
    {
        var connection = await CreateConnectionAsync();
        var refuseKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingSftpClient();
        server.Files["/inbound/batch.zip"] = (Zip(("one.json", Utf8(ExecutionTestKit.Sample.ToJsonString()))), Old);
        await PollAsync(server);
        Assert.Empty(await RunsAsync(refuseKey));
        Assert.True(server.Files.ContainsKey("/inbound/failed/batch.zip"));
        Assert.Contains("file.unsupported_type", Assert.Single(await AuditAsync(SftpFolderPolling.Actions.FileRejected, refuseKey)), StringComparison.Ordinal);

        var connection2 = await CreateConnectionAsync();
        var unpackKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection2, zip: "unpack"));
        var server2 = new RecordingSftpClient();
        server2.Files["/inbound/batch.zip"] = (Zip(("one.json", Utf8(ExecutionTestKit.Sample.ToJsonString())), ("scan.pdf", Utf8("%PDF-1.7"))), Old);
        await PollAsync(server2);
        Assert.Empty(await RunsAsync(unpackKey)); // all or nothing
        Assert.True(server2.Files.ContainsKey("/inbound/failed/batch.zip"));
        Assert.Contains("zip.entry_refused", Assert.Single(await AuditAsync(SftpFolderPolling.Actions.FileRejected, unpackKey)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rar_or_7z_is_unpacked_only_when_the_step_chooses_those_formats()
    {
        // ADR 0072 addendum 1.
        var second = ExecutionTestKit.Sample.DeepClone().AsObject();
        second["invoice"]!["number"] = "INV-RAR-2";
        var rar = Verso.TestFixtures.RarBuilder.Rar4(("in/one.json", Utf8(ExecutionTestKit.Sample.ToJsonString())), ("two.json", Utf8(second.ToJsonString())));
        var sevenZip = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "archives", "stored.7z")); // a.csv and in/b.json

        var zipOnly = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await CreateConnectionAsync(), zip: "unpack"));
        var server = new RecordingSftpClient();
        server.Files["/inbound/batch.rar"] = (rar, Old);
        await PollAsync(server);
        Assert.Empty(await RunsAsync(zipOnly));
        Assert.True(server.Files.ContainsKey("/inbound/failed/batch.rar"));
        Assert.Contains("file.unsupported_type", Assert.Single(await AuditAsync(SftpFolderPolling.Actions.FileRejected, zipOnly)), StringComparison.Ordinal);

        var all = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await CreateConnectionAsync(), zip: "unpack", archiveFormats: "zip-7z-rar"));
        var server2 = new RecordingSftpClient();
        server2.Files["/inbound/batch.rar"] = (rar, Old);
        server2.Files["/inbound/more.7z"] = (sevenZip, Old.AddMinutes(1));
        await PollAsync(server2);

        var fields = (await RunsAsync(all)).Select(r => JsonNode.Parse(r.InputPayload)!["zip"]!)
            .Select(z => $"{(string)z["format"]!}:{(string)z["entry"]!}").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["7z:a.csv", "7z:b.json", "rar:one.json", "rar:two.json"], fields);
        Assert.True(server2.Files.ContainsKey("/inbound/processed/batch.rar"));
        Assert.True(server2.Files.ContainsKey("/inbound/processed/more.7z"));
        var unpacked = await AuditAsync(Application.Ingestion.ZipInput.UnpackedAction, all);
        Assert.Contains(unpacked, d => d.Contains("\"format\":\"rar\"", StringComparison.Ordinal));
        Assert.Contains(unpacked, d => d.Contains("\"format\":\"7z\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_zip_with_bad_files_skipped_runs_the_rest()
    {
        var connection = await CreateConnectionAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, zip: "unpack", zipBadEntries: "skip"));
        var server = new RecordingSftpClient();
        server.Files["/inbound/batch.zip"] = (Zip(("one.json", Utf8(ExecutionTestKit.Sample.ToJsonString())), ("scan.pdf", Utf8("%PDF-1.7"))), Old);

        await PollAsync(server);

        Assert.Single(await RunsAsync(workflowKey));
        Assert.True(server.Files.ContainsKey("/inbound/processed/batch.zip"));
        Assert.Contains("\"skipped\":1", Assert.Single(await AuditAsync(Application.Ingestion.ZipInput.UnpackedAction, workflowKey)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_whose_move_failed_is_moved_on_the_next_poll_without_a_second_run()
    {
        var connection = await CreateConnectionAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, "*.json"));
        var server = new RecordingSftpClient { MoveFailure = "sftp.permission_denied" };
        server.Files["/inbound/invoice.json"] = (Utf8(ExecutionTestKit.Sample.ToJsonString()), Old);
        server.Files["/inbound/notes.txt"] = (Utf8("not matched by the pattern"), Old);

        Assert.Equal(1, (await PollAsync(server)).Started);
        Assert.True(server.Files.ContainsKey("/inbound/invoice.json")); // the run exists, the move failed

        server.MoveFailure = null;
        Assert.Equal(0, (await PollAsync(server)).Polled); // not due yet: polled at most once per "Check for files"
        await MakeDueAsync(workflowKey);
        var again = await PollAsync(server);

        Assert.Equal(0, again.Started);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.True(server.Files.ContainsKey("/inbound/processed/invoice.json"));
        Assert.True(server.Files.ContainsKey("/inbound/notes.txt")); // never touched
    }

    [Fact]
    public async Task A_name_already_in_the_processed_folder_gets_the_run_keys_mark()
    {
        var connection = await CreateConnectionAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingSftpClient();
        server.Files["/inbound/processed/invoice.json"] = (Utf8("{}"), Old);
        server.Files["/inbound/invoice.json"] = (Utf8(ExecutionTestKit.Sample.ToJsonString()), Old);

        await PollAsync(server);

        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.True(server.Files.ContainsKey($"/inbound/processed/invoice-{run.IdempotencyKey[5..13]}.json"));
        Assert.Equal("{}", Encoding.UTF8.GetString(server.Files["/inbound/processed/invoice.json"].Content)); // the old file is never replaced
    }

    [Theory]
    [InlineData(false, null, "sftp.reading_not_allowed")]
    [InlineData(true, "", "sftp.host_key_not_pinned")]
    public async Task Without_the_reading_switch_or_a_pinned_key_nothing_connects_and_the_outage_is_audited_once(bool allowReading, string? fingerprint, string code)
    {
        var connection = await CreateConnectionAsync(allowReading, fingerprint);
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingSftpClient();
        server.Files["/inbound/invoice.json"] = (Utf8(ExecutionTestKit.Sample.ToJsonString()), Old);

        Assert.True((await PollAsync(server)).Failed >= 1);
        await MakeDueAsync(workflowKey);
        await PollAsync(server);

        Assert.Empty(server.Opened);
        Assert.Empty(await RunsAsync(workflowKey));
        var failed = Assert.Single(await AuditAsync(SftpFolderPolling.Actions.PollFailed, workflowKey));
        Assert.Contains(code, failed, StringComparison.Ordinal);
        Assert.Equal(code, await Kit.WithDbAsync(db => db.SftpWatches.Where(w => w.WorkflowKey == workflowKey).Select(w => w.LastCode).SingleAsync()));
    }

    [Fact]
    public async Task A_server_that_refuses_the_session_fails_the_poll_with_its_code()
    {
        var connection = await CreateConnectionAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var server = new RecordingSftpClient { OpenFailure = "sftp.host_key_mismatch" };

        await PollAsync(server);

        Assert.Equal("sftp.host_key_mismatch", await Kit.WithDbAsync(db => db.SftpWatches.Where(w => w.WorkflowKey == workflowKey).Select(w => w.LastCode).SingleAsync()));
        Assert.Empty(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task The_reading_switch_is_off_by_default_audited_when_changed_and_listed_in_the_options()
    {
        var key = await CreateConnectionAsync(allowReading: false);
        var connections = await _client.GetFromJsonAsync<JsonElement>("/api/v1/sftp-connections");
        var created = connections.EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        Assert.False(created.GetProperty("allowReading").GetBoolean());

        using var update = await _client.PutAsJsonAsync($"/api/v1/sftp-connections/{created.GetProperty("id").GetGuid()}",
            new { name = "Partner", host = "sftp.partner.example", userName = "svc-verso", hostKeyFingerprint = Pinned, allowReading = true });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        var options = await _client.GetFromJsonAsync<JsonElement>("/api/v1/sftp-connection-options");
        Assert.True(options.EnumerateArray().Single(o => o.GetProperty("key").GetString() == key).GetProperty("allowsReading").GetBoolean());
        Assert.Single(await AuditAsync(SftpConnectionService.Actions.ReadingChanged, key));
    }
}
