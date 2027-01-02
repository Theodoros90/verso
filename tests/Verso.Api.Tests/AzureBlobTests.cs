using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application;
using Verso.Application.Mail;
using Verso.Application.AzureBlob;
using Verso.Application.Uploads;
using Verso.Application.Workflows;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>Stands in for a storage account: containers with files. Never opens a connection.</summary>
internal sealed class FakeAzureBlob : IAzureBlobClient
{
    public const string Container = "loan-documents";

    private readonly List<(string Folder, AzureBlobFile File, byte[] Content)> _files = [];
    public List<AzureBlobSettings> Opened { get; } = [];
    public List<string> Read { get; } = [];

    /// <summary>The whole names asked for one by one (Get Azure Blob file).</summary>
    public List<string> Found { get; } = [];
    public AzureBlobException? OpenFails { get; set; }
    public Dictionary<string, AzureBlobException> ReadFails { get; } = [];
    public HashSet<string> MissingContainers { get; } = [];

    /// <summary>Adds a file or replaces the one of that name.</summary>
    public void Add(string folder, string name, string content, string version = "1", double minutesOld = 60, bool archived = false, bool block = true) =>
        Add(folder, name, Encoding.UTF8.GetBytes(content), version, minutesOld, archived, block);

    public void Add(string folder, string name, byte[] bytes, string version = "1", double minutesOld = 60, bool archived = false, bool block = true)
    {
        _files.RemoveAll(f => f.File.Name == $"{folder}/{name}");
        _files.Add((folder, new AzureBlobFile($"{folder}/{name}", bytes.Length, "etag-" + version, version, DateTimeOffset.UtcNow.AddMinutes(-minutesOld), block, archived), bytes));
    }

    public Task<IAzureBlobSession> OpenAsync(AzureBlobSettings settings, CancellationToken ct)
    {
        Opened.Add(settings);
        return OpenFails is { } ex ? throw ex : Task.FromResult<IAzureBlobSession>(new Session(this));
    }

    private sealed class Session(FakeAzureBlob server) : IAzureBlobSession
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task ProbeContainerAsync(string container, CancellationToken ct) =>
            server.MissingContainers.Contains(container) ? throw new AzureBlobException("azureblob.container_not_found") : Task.CompletedTask;

        public Task<IReadOnlyList<AzureBlobFile>> ListAsync(string container, string folder, bool subfolders, int maxEntries, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AzureBlobFile>>([.. server._files.Where(f => f.Folder == folder || (subfolders && f.Folder.StartsWith(folder + "/", StringComparison.Ordinal))).Select(f => f.File)]);

        public Task<AzureBlobFile?> FindAsync(string container, string name, CancellationToken ct)
        {
            server.Found.Add(name);
            return Task.FromResult(server._files.Select(f => f.File).SingleOrDefault(f => f.Name == name));
        }

        public Task<byte[]?> ReadAsync(string container, AzureBlobFile file, long maxBytes, CancellationToken ct)
        {
            server.Read.Add(file.FileName);
            return server.ReadFails.TryGetValue(file.FileName, out var ex) ? throw ex : Task.FromResult<byte[]?>(server._files.Single(f => f.File == file).Content);
        }
    }
}

/// <summary>Azure Blob connections and the Azure Blob input (ADR 0098) against a fake Azure Blob Storage. Synthetic data only; nothing is ever contacted.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class AzureBlobTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Secret = "azure-secret-not-real-0123";
    private const string Csv = "number,total\nINV-9,10\n";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly string _folder = $"in-{Guid.NewGuid():N}"; // each test's own: every test's workflows share the database
    private readonly FakeAzureBlob _server = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"ab-{Guid.NewGuid():N}"[..20];

    private static object Body(string key, bool? allowReading = null, string? clientSecret = Secret, string[]? containers = null) => new
    {
        key, name = "Bank " + key, tenantId = "11111111-1111-1111-1111-111111111111", clientId = "22222222-2222-2222-2222-222222222222", account = "bankdocuments",
        containers = containers ?? [FakeAzureBlob.Container], clientSecret, allowReading,
    };

    private async Task<JsonElement> CreateAsync(object body)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/azure-blob-connections", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> ReadableAsync() => (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;

    private Task<List<string>> AuditAsync(string action, string contains) =>
        Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(contains)).Select(a => a.Details ?? "").ToListAsync());

    internal static JsonObject Trigger(string connection, string folder, string existing = "skip", string changed = "ignore", string accept = "CSV, PDF, JSON", string pattern = "", bool subfolders = false) => new()
    {
        ["id"] = "trigger", ["type"] = NodeCatalog.AzureBlobFolder, ["title"] = "Azure Blob", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["connection"] = connection, ["container"] = FakeAzureBlob.Container, ["folder"] = folder, ["subfolders"] = subfolders, ["pattern"] = pattern,
            ["accept"] = accept, ["maxSize"] = "1mb", ["poll"] = "hourly", ["existing"] = existing, ["changed"] = changed,
        },
    };

    /// <summary>One pass of the Worker, with this workflow's step due whatever the time.</summary>
    private async Task PollAsync(string workflowKey)
    {
        await Kit.WithDbAsync(db => db.AzureBlobWatches.Where(w => w.WorkflowKey == workflowKey).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastPollAt, (DateTimeOffset?)null)));
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await new AzureBlobFolderPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server, new AzureBlobInputOptions(),
            new RecordingExecutionJobs(), TimeProvider.System, NullLoggerFactory.Instance).RunOnceAsync(CancellationToken.None);
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        Kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<AzureBlobWatch> WatchAsync(string workflowKey) => Kit.WithDbAsync(db => db.AzureBlobWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));

    // ---- Connections -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_connection_keeps_its_secret_encrypted_and_never_returns_or_audits_it()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key, containers: [" loan-documents ", FakeAzureBlob.Container]));

        Assert.True(created.GetProperty("hasClientSecret").GetBoolean());
        Assert.False(created.GetProperty("allowReading").GetBoolean());
        Assert.Equal([FakeAzureBlob.Container], created.GetProperty("containers").EnumerateArray().Select(s => s.GetString())); // trimmed, listed once
        Assert.DoesNotContain(Secret, created.GetRawText(), StringComparison.Ordinal);
        var stored = await Kit.WithDbAsync(db => db.AzureBlobConnections.AsNoTracking().SingleAsync(c => c.Key == key));
        Assert.DoesNotContain(Secret, stored.SecretProtected!, StringComparison.Ordinal);
        var audits = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Details!.Contains(key)).Select(a => a.Details ?? "").ToListAsync());
        Assert.NotEmpty(audits);
        Assert.All(audits, d => Assert.DoesNotContain(Secret, d, StringComparison.Ordinal));

        using var again = await _client.PostAsJsonAsync("/api/v1/azure-blob-connections", Body(key));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Addresses_bad_names_and_wrong_ids_are_refused()
    {
        foreach (var (field, body) in new (string, object)[]
        {
            ("containers", Body(UniqueKey(), containers: ["https://example.com/loans"])),
            ("containers", Body(UniqueKey(), containers: [])),
            ("containers", Body(UniqueKey(), containers: [.. Enumerable.Range(1, 21).Select(i => $"container-{i}")])),
            ("account", new { key = UniqueKey(), name = "x", tenantId = Guid.NewGuid(), clientId = Guid.NewGuid(), account = "bank.blob.core.windows.net", containers = new[] { FakeAzureBlob.Container } }),
            ("tenantId", new { key = UniqueKey(), name = "x", tenantId = "bank.onmicrosoft.com", clientId = Guid.NewGuid(), account = "bank1", containers = new[] { FakeAzureBlob.Container } }),
        })
        {
            using var response = await _client.PostAsJsonAsync("/api/v1/azure-blob-connections", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(field, out _));
        }
    }

    [Fact]
    public async Task The_reading_switch_is_audited_and_authors_see_the_containers_but_no_ids()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key));
        using var update = await _client.PutAsJsonAsync($"/api/v1/azure-blob-connections/{created.GetProperty("id").GetGuid()}", Body(key, allowReading: true, clientSecret: null));
        Assert.True((await update.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasClientSecret").GetBoolean()); // a missing secret keeps the stored one
        Assert.Single(await AuditAsync(AzureBlobConnectionService.Actions.ReadingChanged, key));

        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var text = await author.GetStringAsync(new Uri("/api/v1/azure-blob-connection-options", UriKind.Relative));
        Assert.DoesNotContain("22222222-2222", text, StringComparison.Ordinal);
        var option = JsonDocument.Parse(text).RootElement.EnumerateArray().Single(o => o.GetProperty("key").GetString() == key);
        Assert.True(option.GetProperty("allowsReading").GetBoolean());
        Assert.Equal(FakeAzureBlob.Container, option.GetProperty("containers")[0].GetString());
    }

    private sealed class NoJobs : IAzureBlobConnectionTestJobs
    {
        public void Enqueue(Guid testId) { }
    }

    private async Task<JsonElement> RunTestAsync(Guid connectionId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        var requested = await new AzureBlobConnectionTests(db, new AzureBlobInputUser(), TimeProvider.System, new NoJobs()).RequestAsync(connectionId, CancellationToken.None);
        await new AzureBlobConnectionTestRunner(db, fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server, TimeProvider.System).RunAsync(requested.Value!.Id, CancellationToken.None);
        return await _client.GetFromJsonAsync<JsonElement>($"/api/v1/azure-blob-connections/tests/{requested.Value.Id}");
    }

    [Fact]
    public async Task Test_connection_reports_each_container_and_fails_when_one_can_not_be_read()
    {
        const string other = "card-letters";
        var id = (await CreateAsync(Body(UniqueKey(), containers: [FakeAzureBlob.Container, other]))).GetProperty("id").GetGuid(); // reading is still off: testing comes first
        var ok = await RunTestAsync(id);
        Assert.Equal("Succeeded", ok.GetProperty("status").GetString());
        Assert.Equal([FakeAzureBlob.Container, other], ok.GetProperty("containers").EnumerateArray().Select(c => c.GetProperty("container").GetString()));
        Assert.Equal(("bankdocuments", Secret), (_server.Opened[0].Account, _server.Opened[0].ClientSecret));

        _server.MissingContainers.Add(other);
        var partly = await RunTestAsync(id);
        Assert.Equal(("Failed", "azureblob.containers_failed"), (partly.GetProperty("status").GetString(), partly.GetProperty("code").GetString()));
        Assert.Equal([true, false], partly.GetProperty("containers").EnumerateArray().Select(s => s.GetProperty("ok").GetBoolean()));
        Assert.Empty(_server.Read);

        _server.OpenFails = new AzureBlobException("azureblob.login_failed");
        Assert.Equal("azureblob.login_failed", (await RunTestAsync(id)).GetProperty("code").GetString());
        var noSecret = (await CreateAsync(Body(UniqueKey(), clientSecret: null))).GetProperty("id").GetGuid();
        Assert.Equal("azureblob.secret_unreadable", (await RunTestAsync(noSecret)).GetProperty("code").GetString());
    }

    // ---- The Azure Blob input -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Files_already_there_are_left_alone_and_each_new_file_runs_once()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder));
        _server.Add(_folder, "old.csv", Csv);
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));

        _server.Add(_folder, "new.csv", Csv);
        _server.Add(_folder, "still-writing.csv", Csv, minutesOld: 0);
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);

        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(AzureBlobInputUser.ActorId, run.SubmittedBy);
        Assert.StartsWith(UploadService.KeyPrefix, run.IdempotencyKey, StringComparison.Ordinal);
        var data = JsonDocument.Parse(run.InputPayload).RootElement;
        Assert.Equal("new.csv", data.GetProperty("upload").GetProperty("fileName").GetString());
        Assert.Contains("INV-9", data.GetProperty("content").GetString(), StringComparison.Ordinal);
        var source = data.GetProperty("azureBlob");
        Assert.Equal(("bankdocuments", FakeAzureBlob.Container, _folder, "new.csv"),
            (source.GetProperty("account").GetString(), source.GetProperty("container").GetString(), source.GetProperty("folder").GetString(), source.GetProperty("name").GetString()));
        var staged = await Kit.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.ExecutionId == run.Id));
        Assert.Equal((UploadKind.AzureBlob, "trigger"), (staged.Kind, staged.StartNodeId));

        using var store = new TestDocumentStore();
        await Kit.RunEngineAsync(run.Id, new FakePdfPrinter(), store, new RecordingExecutionJobs()); // the step takes the file as File upload does
        Assert.Equal(UploadStatus.Taken, (await Kit.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.Id == staged.Id))).Status);
        var step = (await Kit.GetExecutionAsync(run.Id)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "trigger");
        Assert.Equal(("Succeeded", "new.csv"), (step.GetProperty("status").GetString(), step.GetProperty("result").GetProperty("fileName").GetString()));

        Assert.Equal(["new.csv"], _server.Read);
        Assert.DoesNotContain("new.csv", Assert.Single(await AuditAsync(AzureBlobFolderPolling.Actions.FilesReceived, workflowKey)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_existing_files_run_when_the_author_says_so_and_a_later_change_does_nothing_by_default()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run", pattern: "loan*"));
        _server.Add(_folder, "loan-1.csv", Csv);
        _server.Add(_folder, "loan-2.csv", Csv); // the same content in another file is another file
        _server.Add(_folder, "other.csv", Csv);
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);

        _server.Add(_folder, "loan-1.csv", Csv + "INV-10,20\n", version: "2");
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
    }

    [Fact]
    public async Task With_run_again_a_changed_file_runs_once_it_has_been_left_alone()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, changed: "run-again"));
        _server.Add(_folder, "rates.csv", Csv);
        await PollAsync(workflowKey);

        _server.Add(_folder, "rates.csv", Csv + "INV-10,20\n", version: "2", minutesOld: 0); // may still be being written
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));

        _server.Add(_folder, "rates.csv", Csv + "INV-10,20\n", version: "2", minutesOld: 2);
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task A_refused_file_starts_nothing_is_audited_once_and_is_tried_again_when_corrected()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run"));
        _server.Add(_folder, "fake.pdf", "not a pdf");
        _server.Add(_folder, "log.csv", Csv, block: false);
        _server.Add(_folder, "../secret.csv", Csv); // in an address this would lead to another folder
        _server.Add(_folder, "notes.docx", "x");
        _server.Add(_folder, "big.csv", new string('a', 1_100_000));
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);

        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Equal(["fake.pdf"], _server.Read); // the others are refused without being downloaded
        var reasons = (await AuditAsync(AzureBlobFolderPolling.Actions.FileRejected, workflowKey)).Select(d => JsonDocument.Parse(d).RootElement.GetProperty("reason").GetString());
        Assert.Equal(["azureblob.kind_unsupported", "azureblob.name_unsupported", "upload.content_mismatch", "upload.too_large", "upload.type_not_allowed"], reasons.Order(StringComparer.Ordinal));

        _server.Add(_folder, "fake.pdf", "%PDF-1.7 synthetic", version: "2");
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task An_archived_file_is_refused_until_it_is_back_online_and_archiving_a_known_file_does_nothing()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run", changed: "run-again"));
        _server.Add(_folder, "a.csv", Csv, archived: true);
        _server.Add(_folder, "b.csv", Csv);
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.Contains("azureblob.archived", Assert.Single(await AuditAsync(AzureBlobFolderPolling.Actions.FileRejected, workflowKey)), StringComparison.Ordinal);

        _server.Add(_folder, "a.csv", Csv); // online again, the same version
        _server.Add(_folder, "b.csv", Csv, version: "moved", archived: true);
        await PollAsync(workflowKey);
        Assert.Equal(["b.csv", "a.csv"], _server.Read);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
        Assert.Single(await AuditAsync(AzureBlobFolderPolling.Actions.FileRejected, workflowKey));
    }

    [Fact]
    public async Task Sub_folders_are_read_when_ticked_and_capitals_make_another_file()
    {
        var connection = await ReadableAsync();
        var top = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, _folder, existing: "run"));
        var all = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, _folder, existing: "run", subfolders: true));
        _server.Add(_folder, "a.csv", Csv);
        _server.Add(_folder, "A.csv", Csv);
        _server.Add(_folder + "/2026", "a.csv", Csv);
        await PollAsync(top);
        await PollAsync(all);
        Assert.Equal(2, (await RunsAsync(top)).Count);
        var folders = (await RunsAsync(all)).Select(r => JsonDocument.Parse(r.InputPayload).RootElement.GetProperty("azureBlob").GetProperty("folder").GetString());
        Assert.Equal([_folder, _folder, _folder + "/2026"], folders.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task One_file_that_can_not_be_read_does_not_stop_the_others_and_is_tried_again()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run"));
        _server.Add(_folder, "a.csv", Csv, minutesOld: 90);
        _server.Add(_folder, "b.csv", Csv);
        _server.ReadFails["a.csv"] = new AzureBlobException("azureblob.access_denied");
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal("azureblob.access_denied", (await WatchAsync(workflowKey)).LastCode);

        _server.ReadFails.Clear();
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
        Assert.Null((await WatchAsync(workflowKey)).LastCode);
    }

    [Theory]
    [InlineData("azureblob.access_denied")]
    [InlineData("azureblob.file_unreadable")]
    public async Task Files_that_can_not_be_read_never_keep_the_ones_behind_them_waiting_for_ever(string code)
    {
        // The oldest files come first and a check reads at most 25. Azure can refuse single files for ever, such as blobs encrypted with a key of their own.
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run"));
        for (var i = 0; i < 30; i++)
        {
            _server.Add(_folder, $"blocked-{i}.csv", Csv, minutesOld: 500 - i);
            _server.ReadFails[$"blocked-{i}.csv"] = new AzureBlobException(code);
        }

        _server.Add(_folder, "good.csv", Csv);
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(code, (await WatchAsync(workflowKey)).LastCode);

        _server.ReadFails.Clear(); // access given: they are tried again without being changed
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);
        Assert.Equal(31, (await RunsAsync(workflowKey)).Count);
        await PollAsync(workflowKey);
        Assert.Equal(31, (await RunsAsync(workflowKey)).Count);
    }

    [Fact]
    public async Task When_Azure_asks_to_wait_nothing_is_asked_before_then()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run"));
        _server.Add(_folder, "a.csv", Csv);
        _server.ReadFails["a.csv"] = new AzureBlobException("azureblob.throttled", TimeSpan.FromHours(2));
        await PollAsync(workflowKey);
        Assert.InRange((await WatchAsync(workflowKey)).NotBefore!.Value, DateTimeOffset.UtcNow.AddMinutes(115), DateTimeOffset.UtcNow.AddMinutes(121));

        _server.ReadFails.Clear();
        await PollAsync(workflowKey); // due by its interval, but told to wait
        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Single(_server.Read);
    }

    [Fact]
    public async Task Without_the_switch_or_the_container_nothing_connects_and_the_outage_is_audited_once()
    {
        var off = (await CreateAsync(Body(UniqueKey()))).GetProperty("key").GetString()!;
        var elsewhere = (await CreateAsync(Body(UniqueKey(), allowReading: true, containers: ["card-letters"]))).GetProperty("key").GetString()!;
        foreach (var (connection, code) in new[] { (off, "azureblob.reading_not_allowed"), (elsewhere, "azureblob.container_not_allowed") })
        {
            var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, _folder, existing: "run"));
            _server.Add(_folder, "a.csv", Csv);
            await PollAsync(workflowKey);
            await PollAsync(workflowKey);
            Assert.Empty(await RunsAsync(workflowKey));
            Assert.Contains(code, Assert.Single(await AuditAsync(AzureBlobFolderPolling.Actions.PollFailed, workflowKey)), StringComparison.Ordinal);
        }

        Assert.Empty(_server.Read);
    }

    [Fact]
    public async Task A_file_another_Worker_took_at_the_same_moment_starts_no_second_run()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _folder, existing: "run"));
        _server.Add(_folder, "a.csv", Csv);
        await PollAsync(workflowKey);
        var item = await Kit.WithDbAsync(async db =>
        {
            var id = await db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync();
            return await db.AzureBlobItems.AsNoTracking().SingleAsync(i => i.WorkflowId == id);
        });
        Assert.Equal(CloudFileState.Started, item.State);

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        db.AzureBlobItems.Add(AzureBlobItem.Record(item.WorkflowId, item.NodeId, item.ItemKey, item.Version, CloudFileState.Started, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); // the row is saved with the run, so the second run can't be saved either
    }

    [Fact]
    public async Task Publishing_records_what_is_read_and_a_workflow_that_never_ran_can_still_be_deleted()
    {
        var connection = await ReadableAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, _folder));
        Assert.Contains(await AuditAsync("WorkflowPublished", _folder), d => d.Contains("azureBlobReads", StringComparison.Ordinal) && d.Contains(connection, StringComparison.Ordinal));
        _server.Add(_folder, "old.csv", Csv);
        await PollAsync(workflowKey);

        var id = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());
        Assert.Equal(1, await Kit.WithDbAsync(db => db.AzureBlobItems.CountAsync(i => i.WorkflowId == id)));
        using var deactivated = await _client.PostAsync(new Uri($"/api/v1/workflows/{id}/deactivate", UriKind.Relative), null);
        Assert.True(deactivated.IsSuccessStatusCode);
        using var deleted = await _client.DeleteAsync(new Uri($"/api/v1/workflows/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(0, await Kit.WithDbAsync(db => db.AzureBlobItems.CountAsync(i => i.WorkflowId == id)) + await Kit.WithDbAsync(db => db.AzureBlobWatches.CountAsync(w => w.WorkflowId == id)));
    }
}
