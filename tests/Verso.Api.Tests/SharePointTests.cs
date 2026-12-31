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
using Verso.Application.SharePoint;
using Verso.Application.Uploads;
using Verso.Application.Workflows;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>Stands in for Microsoft Graph: libraries with files at their top. Never opens a connection.</summary>
internal sealed class FakeSharePoint : ISharePointClient
{
    public const string Site = "https://bank.sharepoint.com/sites/Loans";

    private readonly List<(string Library, SharePointFile File, byte[] Content)> _files = [];
    public List<SharePointSettings> Opened { get; } = [];
    public List<string> Read { get; } = [];

    /// <summary>The paths asked for one by one (Get SharePoint file); a file is found by its name in any folder.</summary>
    public List<string> Found { get; } = [];
    public SharePointException? OpenFails { get; set; }
    public Dictionary<string, SharePointException> ReadFails { get; } = [];
    public HashSet<string> MissingSites { get; } = [];

    /// <summary>The items of each list by name, the filters asked for and the ids of the items read one by one.</summary>
    public Dictionary<string, List<(SharePointListEntry Entry, JsonObject Fields)>> Lists { get; } = [];
    public List<string> Filters { get; } = [];
    public List<string> ItemsRead { get; } = [];

    /// <summary>What a lookup answers instead of the items that match.</summary>
    public IReadOnlyList<JsonObject>? LookupAnswer { get; set; }

    public void AddItem(string list, string id, JsonObject fields, double minutesOld = 60)
    {
        if (!Lists.TryGetValue(list, out var items))
        {
            Lists[list] = items = [];
        }

        items.Add((new SharePointListEntry(id, DateTimeOffset.UtcNow.AddMinutes(-minutesOld)), fields));
    }

    /// <summary>Adds a file or replaces the one of that name (same id, new content).</summary>
    public void Add(string library, string name, string content, string version = "1", double minutesOld = 60, bool malware = false) =>
        Add(library, name, Encoding.UTF8.GetBytes(content), version, minutesOld, malware);

    public void Add(string library, string name, byte[] bytes, string version = "1", double minutesOld = 60, bool malware = false)
    {
        _files.RemoveAll(f => f.Library == library && f.File.Name == name);
        _files.Add((library, new SharePointFile("drive-" + library, "id-" + name, name, bytes.Length, version, DateTimeOffset.UtcNow.AddMinutes(-minutesOld), malware), bytes));
    }

    public Task<ISharePointSession> OpenAsync(SharePointSettings settings, CancellationToken ct)
    {
        Opened.Add(settings);
        return OpenFails is { } ex ? throw ex : Task.FromResult<ISharePointSession>(new Session(this));
    }

    private sealed class Session(FakeSharePoint server) : ISharePointSession
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<(string Name, int Libraries, int Lists)> DescribeSiteAsync(string site, CancellationToken ct) =>
            server.MissingSites.Contains(site) ? throw new SharePointException("sharepoint.site_not_found") : Task.FromResult(("Loans", 2, 5));

        public Task<IReadOnlyList<SharePointFile>> ListFolderAsync(string site, string library, string folder, int maxEntries, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SharePointFile>>([.. server._files.Where(f => f.Library == library).Select(f => f.File)]);

        public Task<SharePointFile?> FindFileAsync(string site, string library, string path, CancellationToken ct)
        {
            server.Found.Add(path);
            return Task.FromResult(server._files.Where(f => f.Library == library && f.File.Name == path[(path.LastIndexOf('/') + 1)..]).Select(f => f.File).SingleOrDefault());
        }

        public Task<SharePointListRef> FindListAsync(string site, string list, CancellationToken ct) =>
            server.Lists.ContainsKey(list) ? Task.FromResult(new SharePointListRef(site, list)) : throw new SharePointException("sharepoint.list_not_found");

        public Task<IReadOnlyList<SharePointListEntry>> ListItemsAsync(SharePointListRef list, IReadOnlyList<SharePointCondition> conditions, int maxItems, CancellationToken ct)
        {
            server.Filters.Add(SharePointListRules.Filter(conditions));
            return Task.FromResult<IReadOnlyList<SharePointListEntry>>([.. server.Lists[list.ListId].Select(i => i.Entry)]);
        }

        public Task<JsonObject?> ReadItemAsync(SharePointListRef list, string itemId, IReadOnlyList<string> columns, CancellationToken ct)
        {
            server.ItemsRead.Add(itemId);
            return server.ReadFails.TryGetValue(itemId, out var ex) ? throw ex
                : Task.FromResult(server.Lists[list.ListId].Where(i => i.Entry.Id == itemId).Select(i => Pick(i.Fields, columns)).SingleOrDefault());
        }

        public Task<IReadOnlyList<JsonObject>> FindItemsAsync(SharePointListRef list, string filter, IReadOnlyList<string> columns, CancellationToken ct)
        {
            server.Filters.Add(filter);
            return Task.FromResult(server.LookupAnswer
                ?? [.. server.Lists[list.ListId].Where(i => i.Fields.Any(f => filter == $"fields/{f.Key} eq '{f.Value}'" || filter == $"fields/{f.Key} eq {f.Value}")).Select(i => Pick(i.Fields, columns))]);
        }

        private static JsonObject Pick(JsonObject fields, IReadOnlyList<string> columns) => new(columns.Select(c => KeyValuePair.Create(c, fields[c]?.DeepClone())));

        public Task<byte[]?> ReadAsync(SharePointFile file, long maxBytes, CancellationToken ct)
        {
            server.Read.Add(file.Name);
            return server.ReadFails.TryGetValue(file.Name, out var ex) ? throw ex : Task.FromResult<byte[]?>(server._files.Single(f => f.File == file).Content);
        }
    }
}

/// <summary>SharePoint connections and the SharePoint folder input (ADR 0097) against a fake SharePoint. Synthetic data only; nothing is ever contacted.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class SharePointTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Secret = "sharepoint-secret-not-real-0123";
    private const string Csv = "number,total\nINV-9,10\n";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly string _library = $"Library {Guid.NewGuid():N}"; // each test's own: every test's workflows share the database
    private readonly FakeSharePoint _server = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"sp-{Guid.NewGuid():N}"[..20];

    private static object Body(string key, bool? allowReading = null, string? clientSecret = Secret, string[]? sites = null) => new
    {
        key, name = "Bank " + key, tenantId = "11111111-1111-1111-1111-111111111111", clientId = "22222222-2222-2222-2222-222222222222",
        sites = sites ?? [FakeSharePoint.Site], clientSecret, allowReading,
    };

    private async Task<JsonElement> CreateAsync(object body)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/sharepoint-connections", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> ReadableAsync() => (await CreateAsync(Body(UniqueKey(), allowReading: true))).GetProperty("key").GetString()!;

    private Task<List<string>> AuditAsync(string action, string contains) =>
        Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(contains)).Select(a => a.Details ?? "").ToListAsync());

    internal static JsonObject Trigger(string connection, string library, string existing = "skip", string changed = "ignore", string accept = "CSV, PDF, JSON", string pattern = "") => new()
    {
        ["id"] = "trigger", ["type"] = NodeCatalog.SharePointFolder, ["title"] = "SharePoint folder", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["connection"] = connection, ["site"] = FakeSharePoint.Site, ["library"] = library, ["folder"] = "", ["pattern"] = pattern,
            ["accept"] = accept, ["maxSize"] = "1mb", ["poll"] = "hourly", ["existing"] = existing, ["changed"] = changed,
        },
    };

    /// <summary>One pass of the Worker, with this workflow's step due whatever the time.</summary>
    private async Task PollAsync(string workflowKey)
    {
        await Kit.WithDbAsync(db => db.SharePointWatches.Where(w => w.WorkflowKey == workflowKey).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastPollAt, (DateTimeOffset?)null)));
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await new SharePointFolderPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server, new SharePointInputOptions(),
            new RecordingExecutionJobs(), TimeProvider.System, NullLoggerFactory.Instance).RunOnceAsync(CancellationToken.None);
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        Kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<SharePointWatch> WatchAsync(string workflowKey) => Kit.WithDbAsync(db => db.SharePointWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));

    // ---- Connections -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_connection_keeps_its_secret_encrypted_and_never_returns_or_audits_it()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key, sites: ["https://Bank.sharepoint.com/sites/Loans/", FakeSharePoint.Site]));

        Assert.True(created.GetProperty("hasClientSecret").GetBoolean());
        Assert.False(created.GetProperty("allowReading").GetBoolean());
        Assert.Equal([FakeSharePoint.Site], created.GetProperty("sites").EnumerateArray().Select(s => s.GetString())); // normalised, listed once
        Assert.DoesNotContain(Secret, created.GetRawText(), StringComparison.Ordinal);
        var stored = await Kit.WithDbAsync(db => db.SharePointConnections.AsNoTracking().SingleAsync(c => c.Key == key));
        Assert.DoesNotContain(Secret, stored.SecretProtected!, StringComparison.Ordinal);
        var audits = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Details!.Contains(key)).Select(a => a.Details ?? "").ToListAsync());
        Assert.NotEmpty(audits);
        Assert.All(audits, d => Assert.DoesNotContain(Secret, d, StringComparison.Ordinal));

        using var again = await _client.PostAsJsonAsync("/api/v1/sharepoint-connections", Body(key));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Sites_elsewhere_and_wrong_ids_are_refused()
    {
        foreach (var (field, body) in new (string, object)[]
        {
            ("sites", Body(UniqueKey(), sites: ["https://example.com/sites/Loans"])),
            ("sites", Body(UniqueKey(), sites: [])),
            ("sites", Body(UniqueKey(), sites: [.. Enumerable.Range(1, 21).Select(i => $"https://bank.sharepoint.com/sites/S{i}")])),
            ("tenantId", new { key = UniqueKey(), name = "x", tenantId = "bank.onmicrosoft.com", clientId = Guid.NewGuid(), sites = new[] { FakeSharePoint.Site } }),
        })
        {
            using var response = await _client.PostAsJsonAsync("/api/v1/sharepoint-connections", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(field, out _));
        }
    }

    [Fact]
    public async Task The_reading_switch_is_audited_and_authors_see_the_sites_but_no_ids()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key));
        using var update = await _client.PutAsJsonAsync($"/api/v1/sharepoint-connections/{created.GetProperty("id").GetGuid()}", Body(key, allowReading: true, clientSecret: null));
        Assert.True((await update.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasClientSecret").GetBoolean()); // a missing secret keeps the stored one
        Assert.Single(await AuditAsync(SharePointConnectionService.Actions.ReadingChanged, key));

        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var text = await author.GetStringAsync(new Uri("/api/v1/sharepoint-connection-options", UriKind.Relative));
        Assert.DoesNotContain("22222222-2222", text, StringComparison.Ordinal);
        var option = JsonDocument.Parse(text).RootElement.EnumerateArray().Single(o => o.GetProperty("key").GetString() == key);
        Assert.True(option.GetProperty("allowsReading").GetBoolean());
        Assert.Equal(FakeSharePoint.Site, option.GetProperty("sites")[0].GetString());
    }

    private sealed class NoJobs : ISharePointConnectionTestJobs
    {
        public void Enqueue(Guid testId) { }
    }

    private async Task<JsonElement> RunTestAsync(Guid connectionId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        var requested = await new SharePointConnectionTests(db, new SharePointInputUser(), TimeProvider.System, new NoJobs()).RequestAsync(connectionId, CancellationToken.None);
        await new SharePointConnectionTestRunner(db, fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server, TimeProvider.System).RunAsync(requested.Value!.Id, CancellationToken.None);
        return await _client.GetFromJsonAsync<JsonElement>($"/api/v1/sharepoint-connections/tests/{requested.Value.Id}");
    }

    [Fact]
    public async Task Test_connection_reports_each_site_and_fails_when_one_can_not_be_read()
    {
        const string other = "https://bank.sharepoint.com/sites/Other";
        var id = (await CreateAsync(Body(UniqueKey(), sites: [FakeSharePoint.Site, other]))).GetProperty("id").GetGuid(); // reading is still off: testing comes first
        var ok = await RunTestAsync(id);
        Assert.Equal("Succeeded", ok.GetProperty("status").GetString());
        Assert.Equal((2, 5), (ok.GetProperty("sites")[0].GetProperty("libraries").GetInt32(), ok.GetProperty("sites")[0].GetProperty("lists").GetInt32()));
        Assert.Equal(Secret, _server.Opened[0].ClientSecret);

        _server.MissingSites.Add(other);
        var partly = await RunTestAsync(id);
        Assert.Equal(("Failed", "sharepoint.sites_failed"), (partly.GetProperty("status").GetString(), partly.GetProperty("code").GetString()));
        Assert.Equal([true, false], partly.GetProperty("sites").EnumerateArray().Select(s => s.GetProperty("ok").GetBoolean()));
        Assert.Empty(_server.Read);

        _server.OpenFails = new SharePointException("sharepoint.login_failed");
        Assert.Equal("sharepoint.login_failed", (await RunTestAsync(id)).GetProperty("code").GetString());
        var noSecret = (await CreateAsync(Body(UniqueKey(), clientSecret: null))).GetProperty("id").GetGuid();
        Assert.Equal("sharepoint.secret_unreadable", (await RunTestAsync(noSecret)).GetProperty("code").GetString());
    }

    // ---- The SharePoint folder input -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Files_already_there_are_left_alone_and_each_new_file_runs_once()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library));
        _server.Add(_library, "old.csv", Csv);
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));

        _server.Add(_library, "new.csv", Csv);
        _server.Add(_library, "still-writing.csv", Csv, minutesOld: 0);
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);

        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(SharePointInputUser.ActorId, run.SubmittedBy);
        Assert.StartsWith(UploadService.KeyPrefix, run.IdempotencyKey, StringComparison.Ordinal);
        var data = JsonDocument.Parse(run.InputPayload).RootElement;
        Assert.Equal("new.csv", data.GetProperty("upload").GetProperty("fileName").GetString());
        Assert.Contains("INV-9", data.GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal((FakeSharePoint.Site, _library, "new.csv"),
            (data.GetProperty("sharepoint").GetProperty("site").GetString(), data.GetProperty("sharepoint").GetProperty("library").GetString(), data.GetProperty("sharepoint").GetProperty("name").GetString()));
        var staged = await Kit.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.ExecutionId == run.Id));
        Assert.Equal((UploadKind.SharePoint, "trigger"), (staged.Kind, staged.StartNodeId));

        using var store = new TestDocumentStore();
        await Kit.RunEngineAsync(run.Id, new FakePdfPrinter(), store, new RecordingExecutionJobs()); // the step takes the file as File upload does
        Assert.Equal(UploadStatus.Taken, (await Kit.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.Id == staged.Id))).Status);
        var step = (await Kit.GetExecutionAsync(run.Id)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "trigger");
        Assert.Equal(("Succeeded", "new.csv"), (step.GetProperty("status").GetString(), step.GetProperty("result").GetProperty("fileName").GetString()));

        Assert.Equal(["new.csv"], _server.Read);
        Assert.DoesNotContain("new.csv", Assert.Single(await AuditAsync(SharePointFolderPolling.Actions.FilesReceived, workflowKey)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_existing_files_run_when_the_author_says_so_and_a_later_change_does_nothing_by_default()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library, existing: "run", pattern: "loan*"));
        _server.Add(_library, "loan-1.csv", Csv);
        _server.Add(_library, "loan-2.csv", Csv); // the same content in another file is another file
        _server.Add(_library, "other.csv", Csv);
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);

        _server.Add(_library, "loan-1.csv", Csv + "INV-10,20\n", version: "2");
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
    }

    [Fact]
    public async Task With_run_again_a_changed_file_runs_once_it_has_been_left_alone()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library, changed: "run-again"));
        _server.Add(_library, "rates.csv", Csv);
        await PollAsync(workflowKey);

        _server.Add(_library, "rates.csv", Csv + "INV-10,20\n", version: "2", minutesOld: 5); // someone may still be editing
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));

        _server.Add(_library, "rates.csv", Csv + "INV-10,20\n", version: "2", minutesOld: 11);
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task A_refused_file_starts_nothing_is_audited_once_and_is_tried_again_when_corrected()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library, existing: "run"));
        _server.Add(_library, "fake.pdf", "not a pdf");
        _server.Add(_library, "infected.csv", Csv, malware: true);
        _server.Add(_library, "notes.docx", "x");
        _server.Add(_library, "big.csv", new string('a', 1_100_000));
        await PollAsync(workflowKey);
        await PollAsync(workflowKey);

        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Equal(["fake.pdf"], _server.Read); // the others are refused without being downloaded
        var reasons = (await AuditAsync(SharePointFolderPolling.Actions.FileRejected, workflowKey)).Select(d => JsonDocument.Parse(d).RootElement.GetProperty("reason").GetString());
        Assert.Equal(["file.malware", "upload.content_mismatch", "upload.too_large", "upload.type_not_allowed"], reasons.Order(StringComparer.Ordinal));

        _server.Add(_library, "fake.pdf", "%PDF-1.7 synthetic", version: "2");
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task One_file_that_can_not_be_read_does_not_stop_the_others_and_is_tried_again()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library, existing: "run"));
        _server.Add(_library, "a.csv", Csv, minutesOld: 90);
        _server.Add(_library, "b.csv", Csv);
        _server.ReadFails["a.csv"] = new SharePointException("sharepoint.redirect_refused");
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal("sharepoint.redirect_refused", (await WatchAsync(workflowKey)).LastCode);

        _server.ReadFails.Clear();
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
        Assert.Null((await WatchAsync(workflowKey)).LastCode);
    }

    [Fact]
    public async Task When_SharePoint_asks_to_wait_nothing_is_asked_before_then()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library, existing: "run"));
        _server.Add(_library, "a.csv", Csv);
        _server.ReadFails["a.csv"] = new SharePointException("sharepoint.throttled", TimeSpan.FromHours(2));
        await PollAsync(workflowKey);
        Assert.InRange((await WatchAsync(workflowKey)).NotBefore!.Value, DateTimeOffset.UtcNow.AddMinutes(115), DateTimeOffset.UtcNow.AddMinutes(121));

        _server.ReadFails.Clear();
        await PollAsync(workflowKey); // due by its interval, but told to wait
        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Single(_server.Read);
    }

    [Fact]
    public async Task Without_the_switch_or_the_site_nothing_connects_and_the_outage_is_audited_once()
    {
        var off = (await CreateAsync(Body(UniqueKey()))).GetProperty("key").GetString()!;
        var elsewhere = (await CreateAsync(Body(UniqueKey(), allowReading: true, sites: ["https://bank.sharepoint.com/sites/Other"]))).GetProperty("key").GetString()!;
        foreach (var (connection, code) in new[] { (off, "sharepoint.reading_not_allowed"), (elsewhere, "sharepoint.site_not_allowed") })
        {
            var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, _library, existing: "run"));
            _server.Add(_library, "a.csv", Csv);
            await PollAsync(workflowKey);
            await PollAsync(workflowKey);
            Assert.Empty(await RunsAsync(workflowKey));
            Assert.Contains(code, Assert.Single(await AuditAsync(SharePointFolderPolling.Actions.PollFailed, workflowKey)), StringComparison.Ordinal);
        }

        Assert.Empty(_server.Read);
    }

    [Fact]
    public async Task A_file_another_Worker_took_at_the_same_moment_starts_no_second_run()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ReadableAsync(), _library, existing: "run"));
        _server.Add(_library, "a.csv", Csv);
        await PollAsync(workflowKey);
        var item = await Kit.WithDbAsync(async db =>
        {
            var id = await db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync();
            return await db.SharePointItems.AsNoTracking().SingleAsync(i => i.WorkflowId == id);
        });
        Assert.Equal(SharePointItemState.Started, item.State);

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        db.SharePointItems.Add(SharePointItem.Record(item.WorkflowId, item.NodeId, item.ItemKey, item.Version, SharePointItemState.Started, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); // the row is saved with the run, so the second run can't be saved either
    }

    [Fact]
    public async Task Publishing_records_what_is_read_and_a_workflow_that_never_ran_can_still_be_deleted()
    {
        var connection = await ReadableAsync();
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, _library));
        Assert.Contains(await AuditAsync("WorkflowPublished", _library), d => d.Contains("sharePointReads", StringComparison.Ordinal) && d.Contains(connection, StringComparison.Ordinal));
        _server.Add(_library, "old.csv", Csv);
        await PollAsync(workflowKey);

        var id = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());
        Assert.Equal(1, await Kit.WithDbAsync(db => db.SharePointItems.CountAsync(i => i.WorkflowId == id)));
        using var deactivated = await _client.PostAsync(new Uri($"/api/v1/workflows/{id}/deactivate", UriKind.Relative), null);
        Assert.True(deactivated.IsSuccessStatusCode);
        using var deleted = await _client.DeleteAsync(new Uri($"/api/v1/workflows/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(0, await Kit.WithDbAsync(db => db.SharePointItems.CountAsync(i => i.WorkflowId == id)) + await Kit.WithDbAsync(db => db.SharePointWatches.CountAsync(w => w.WorkflowId == id)));
    }
}
