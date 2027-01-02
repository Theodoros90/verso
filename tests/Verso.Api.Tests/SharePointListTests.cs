using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Executions;
using Verso.Rendering;
using Verso.Application.Mail;
using Verso.Application.SharePoint;
using Verso.Application.Workflows;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>The SharePoint list input and the SharePoint source of Lookup / enrich data (ADR 0097, stage 3) against a fake SharePoint. Synthetic data only.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class SharePointListTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Marker = "Wombat List Holdings";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly string _list = $"List {Guid.NewGuid():N}"; // each test's own: every test's workflows share the database
    private readonly FakeSharePoint _server = new();
    private readonly TestDocumentStore _store = new();
    private readonly CapturingPdfPrinter _printer = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private async Task<string> ConnectionAsync(bool allowReading = true)
    {
        var key = $"spl-{Guid.NewGuid():N}"[..20];
        using var response = await _client.PostAsJsonAsync("/api/v1/sharepoint-connections", new
        {
            key, name = "Bank " + key, tenantId = Guid.NewGuid(), clientId = Guid.NewGuid(), sites = new[] { FakeSharePoint.Site }, clientSecret = "not-a-real-secret", allowReading,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return key;
    }

    internal static JsonObject Trigger(string connection, string list, string existing = "skip", JsonArray? filter = null, string nodeId = "trigger") => new()
    {
        ["id"] = nodeId, ["type"] = NodeCatalog.SharePointList, ["title"] = "SharePoint list", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["connection"] = connection, ["site"] = FakeSharePoint.Site, ["list"] = list, ["columns"] = "Title, Amount",
            ["filter"] = filter ?? [], ["existing"] = existing, ["cron"] = "0 3 1 1 *", ["tz"] = "UTC",
        },
    };

    private static JsonObject Loan(string title, decimal? amount = 10) => new() { ["Title"] = title, ["Amount"] = amount, ["Private"] = "not chosen" };

    private async Task PassAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await new SharePointListPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server, new SharePointInputOptions(),
            new RecordingExecutionJobs(), TimeProvider.System, NullLoggerFactory.Instance).RunOnceAsync(CancellationToken.None);
    }

    /// <summary>One scheduled time of this workflow's step: the first pass only plans it.</summary>
    private async Task PollAsync(string workflowKey)
    {
        await PassAsync();
        Assert.True(await Kit.WithDbAsync(db => db.SharePointWatches.Where(w => w.WorkflowKey == workflowKey)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.NextDueAt, DateTimeOffset.UtcNow.AddSeconds(-1)))) >= 1);
        await PassAsync();
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        Kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<SharePointWatch> WatchAsync(string workflowKey) => Kit.WithDbAsync(db => db.SharePointWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));

    private Task<List<string>> AuditAsync(string action, string contains) =>
        Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(contains)).Select(a => a.Details ?? "").ToListAsync());

    // ---- The list input ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Items_already_there_are_left_alone_and_each_new_item_runs_once_at_the_scheduled_times()
    {
        var filter = new JsonArray(new JsonObject { ["column"] = "Status", ["comparison"] = "eq", ["type"] = "text", ["value"] = "Approved" });
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list, filter: filter));
        _server.AddItem(_list, "1", Loan("old"));
        await PassAsync();
        Assert.Empty(_server.Filters); // nothing is asked before the first scheduled time
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Empty(_server.ItemsRead); // values are read only for a run

        _server.AddItem(_list, "2", Loan(Marker, 12.5m));
        await PollAsync(workflowKey);
        _server.Lists[_list][1].Fields["Title"] = "changed later";
        await PollAsync(workflowKey);

        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(SharePointListUser.ActorId, run.SubmittedBy);
        Assert.StartsWith(SharePointListPolling.RunKeyPrefix, run.IdempotencyKey, StringComparison.Ordinal);
        var item = JsonDocument.Parse(run.InputPayload).RootElement.GetProperty("item");
        Assert.Equal("2", item.GetProperty("id").GetString());
        Assert.True(item.GetProperty("createdAt").TryGetDateTimeOffset(out _));
        Assert.Equal($$"""{"Title":"{{Marker}}","Amount":12.5}""", item.GetProperty("fields").GetRawText());
        Assert.All(_server.Filters, f => Assert.Equal("fields/Status eq 'Approved'", f));
        Assert.DoesNotContain(Marker, Assert.Single(await AuditAsync(SharePointListPolling.Actions.ItemsReceived, workflowKey)), StringComparison.Ordinal);

        await Kit.RunEngineAsync(run.Id, new FakePdfPrinter(), _store, new RecordingExecutionJobs());
        var step = (await Kit.GetExecutionAsync(run.Id)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "trigger");
        Assert.Equal("Succeeded", step.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Existing_items_run_when_the_author_says_so_a_hundred_at_a_time_oldest_first()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list, existing: "run"));
        for (var i = 0; i < SharePointListPolling.MaxRunsPerPoll + 2; i++)
        {
            _server.AddItem(_list, $"{i}", Loan($"L{i}"), minutesOld: i + 1);
        }

        await PollAsync(workflowKey);
        Assert.Equal(SharePointListPolling.MaxRunsPerPoll, (await RunsAsync(workflowKey)).Count);
        Assert.DoesNotContain("0", _server.ItemsRead); // the newest waits
        await PollAsync(workflowKey);
        Assert.Equal(SharePointListPolling.MaxRunsPerPoll + 2, (await RunsAsync(workflowKey)).Count);
    }

    [Fact]
    public async Task An_item_too_large_for_a_run_is_refused_once_and_one_that_can_not_be_read_is_tried_again()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list, existing: "run"));
        _server.AddItem(_list, "big", Loan(new string('x', 2_000_000)));
        _server.AddItem(_list, "denied", Loan("later"));
        _server.AddItem(_list, "good", Loan("now"));
        _server.ReadFails["denied"] = new SharePointException("sharepoint.access_denied");
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal("sharepoint.access_denied", (await WatchAsync(workflowKey)).LastCode);

        _server.ReadFails.Clear();
        await PollAsync(workflowKey);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
        Assert.Equal(["big", "denied", "good"], _server.ItemsRead.Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(1, _server.ItemsRead.Count(i => i == "big"));
        Assert.Contains("item.data_refused", Assert.Single(await AuditAsync(SharePointListPolling.Actions.ItemRejected, workflowKey)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_check_is_audited_once_tried_again_soon_and_never_before_SharePoint_said()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list));
        await PollAsync(workflowKey); // no such list
        await PollAsync(workflowKey);
        Assert.Contains("sharepoint.list_not_found", Assert.Single(await AuditAsync(SharePointFolderPolling.Actions.PollFailed, workflowKey)), StringComparison.Ordinal);
        Assert.InRange((await WatchAsync(workflowKey)).NextDueAt!.Value, DateTimeOffset.UtcNow.AddMinutes(3), DateTimeOffset.UtcNow.AddMinutes(6));

        _server.OpenFails = new SharePointException("sharepoint.throttled", TimeSpan.FromHours(2));
        await PollAsync(workflowKey);
        Assert.InRange((await WatchAsync(workflowKey)).NextDueAt!.Value, DateTimeOffset.UtcNow.AddMinutes(115), DateTimeOffset.UtcNow.AddMinutes(121));

        var off = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(allowReading: false), _list));
        _server.OpenFails = null;
        var opened = _server.Opened.Count;
        await PollAsync(off);
        Assert.Equal("sharepoint.reading_not_allowed", (await WatchAsync(off)).LastCode);
        Assert.Equal(opened, _server.Opened.Count); // refused before the secret is read or anything connects
    }

    [Fact]
    public async Task A_missed_time_is_not_caught_up_but_its_items_run_at_the_next()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list, existing: "run"));
        _server.AddItem(_list, "1", Loan("a"));
        await PassAsync();
        await Kit.WithDbAsync(db => db.SharePointWatches.Where(w => w.WorkflowKey == workflowKey).ExecuteUpdateAsync(s => s.SetProperty(w => w.NextDueAt, DateTimeOffset.UtcNow.AddHours(-1))));
        await PassAsync();
        Assert.Empty(await RunsAsync(workflowKey));
        Assert.True((await WatchAsync(workflowKey)).NextDueAt > DateTimeOffset.UtcNow);
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task After_the_filter_changed_the_items_it_matches_then_are_already_there()
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list));
        _server.Lists[_list] = [];
        await PollAsync(workflowKey);
        _server.AddItem(_list, "1", Loan("matched only by the new filter"));
        await Kit.WithDbAsync(db => db.SharePointWatches.Where(w => w.WorkflowKey == workflowKey).ExecuteUpdateAsync(s => s.SetProperty(w => w.SourceKey, new string('0', 64)))); // as if followed with another filter
        await PollAsync(workflowKey);
        Assert.Empty(await RunsAsync(workflowKey));
        _server.AddItem(_list, "2", Loan("new"));
        await PollAsync(workflowKey);
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task Publishing_records_the_list_and_filter_and_a_workflow_that_never_ran_can_still_be_deleted()
    {
        var filter = new JsonArray(new JsonObject { ["column"] = "Amount", ["comparison"] = "gt", ["type"] = "number", ["value"] = "1000" });
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(trigger: Trigger(await ConnectionAsync(), _list, filter: filter));
        var published = JsonDocument.Parse(Assert.Single(await AuditAsync("WorkflowPublished", _list))).RootElement.GetProperty("sharePointReads")[0];
        Assert.Equal((_list, "fields/Amount gt 1000"), (published.GetProperty("list").GetString(), published.GetProperty("filter").GetString()));

        _server.AddItem(_list, "1", Loan("old"));
        await PollAsync(workflowKey);
        var id = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());
        Assert.Equal(1, await Kit.WithDbAsync(db => db.SharePointItems.CountAsync(i => i.WorkflowId == id && i.State == SharePointItemState.Existing)));
        using var deactivated = await _client.PostAsync(new Uri($"/api/v1/workflows/{id}/deactivate", UriKind.Relative), null);
        using var deleted = await _client.DeleteAsync(new Uri($"/api/v1/workflows/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    // ---- The lookup --------------------------------------------------------------------------------------------------------------------------

    private async Task<JsonObject> LookupAsync(string missing = "fail", string type = "text", string columns = "name, address, vatNumber", bool allowReading = true) => new()
    {
        ["source"] = "sharepoint", ["sharePointConnection"] = await ConnectionAsync(allowReading), ["site"] = FakeSharePoint.Site, ["list"] = _list,
        ["listColumn"] = "PoNumber", ["listColumnType"] = type, ["listColumns"] = columns, ["key"] = "invoice.poNumber", ["destination"] = "customer", ["missing"] = missing,
    };

    private void AddCustomer(string id, JsonNode key, string name = Marker) =>
        _server.AddItem(_list, id, new JsonObject { ["PoNumber"] = key, ["name"] = name, ["address"] = "1 Synthetic Row, 0000 Nowhere", ["vatNumber"] = "CY00000000Z" });

    private async Task<(JsonElement Execution, JsonElement Step)> RunLookupAsync(JsonObject config, JsonNode key)
    {
        var workflowKey = await Kit.PublishInvoiceWorkflowAsync(lookupConfig: config);
        var data = ExecutionTestKit.Sample.DeepClone();
        data["invoice"]!["poNumber"] = key;
        var id = await Kit.SubmitNewAsync(workflowKey, data);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var lookup = new SharePointLookup(scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server);
        await Kit.RunEngineAsync(id, _printer, _store, new RecordingExecutionJobs(), sharePointLookup: lookup);
        var execution = await Kit.GetExecutionAsync(id);
        return (execution, execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "lookup"));
    }

    [Fact]
    public async Task The_item_with_the_key_is_put_under_the_result_field_and_its_values_stay_out_of_the_step_result()
    {
        AddCustomer("1", "PO-8");
        _server.LookupAnswer = [new JsonObject { ["PoNumber"] = "PO-7", ["name"] = Marker, ["address"] = "1 Synthetic Row", ["vatNumber"] = "CY00000000Z" }];
        var (execution, step) = await RunLookupAsync(await LookupAsync(), "po-7"); // capitals make no difference to SharePoint

        Assert.Equal("fields/PoNumber eq 'po-7'", Assert.Single(_server.Filters));

        Assert.True(execution.GetProperty("status").GetString() == "Succeeded", execution.GetRawText());
        Assert.Contains(Marker, _printer.Html, StringComparison.Ordinal); // the document uses the looked-up values
        Assert.Equal("found", step.GetProperty("outputPort").GetString());
        Assert.True(step.GetProperty("result").GetProperty("matched").GetBoolean());
        Assert.DoesNotContain(Marker, step.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("po-7", step.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_item_with_the_key_ends_the_run_rejected_when_the_author_says_so()
    {
        AddCustomer("1", "PO-8");
        var (execution, _) = await RunLookupAsync(await LookupAsync(), "PO-7");
        Assert.Equal(("Rejected", "data.lookup_not_found"), (execution.GetProperty("status").GetString(), execution.GetProperty("failureCode").GetString()));
    }

    /// <summary>Stands in for Chromium and keeps what was printed.</summary>
    private sealed class CapturingPdfPrinter : IPdfPrinter
    {
        public string Html { get; private set; } = "";

        public Task<PdfOutput> PrintAsync(PrintDocument document, CancellationToken cancellationToken)
        {
            Html += document.HeaderTemplate + document.BodyHtml + document.FooterTemplate;
            return Task.FromResult(new PdfOutput(Encoding.ASCII.GetBytes($"%PDF-1.7\n% fake {Guid.NewGuid():N}\n%%EOF\n"), 0, 1));
        }
    }

    [Fact]
    public async Task A_number_column_is_searched_with_a_number_and_a_key_that_is_none_is_the_datas_fault()
    {
        AddCustomer("1", 42);
        var (execution, _) = await RunLookupAsync(await LookupAsync(type: "number"), "42");
        Assert.Equal("Succeeded", execution.GetProperty("status").GetString());
        Assert.Equal("fields/PoNumber eq 42", _server.Filters[^1]);

        (execution, var step) = await RunLookupAsync(await LookupAsync(type: "number"), "42 or 1 eq 1");
        Assert.Equal("data.lookup_invalid", execution.GetProperty("failureCode").GetString());
        Assert.Equal("lookup.key_invalid", step.GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Single(_server.Filters);
    }

    [Fact]
    public async Task Two_items_are_never_guessed_between_and_no_match_can_continue_empty()
    {
        AddCustomer("1", "PO-9", "One");
        AddCustomer("2", "PO-9", "Two");
        var (execution, step) = await RunLookupAsync(await LookupAsync(), "PO-9");
        Assert.Equal("data.lookup_invalid", execution.GetProperty("failureCode").GetString());
        Assert.Equal("lookup.not_unique", step.GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());

        (_, step) = await RunLookupAsync(await LookupAsync(missing: "continue"), "PO-none");
        Assert.Equal("found", step.GetProperty("outputPort").GetString());
        Assert.False(step.GetProperty("result").GetProperty("matched").GetBoolean());
    }

    [Fact]
    public async Task An_item_without_the_key_is_never_used_and_a_connection_that_may_not_read_is_not_opened()
    {
        _server.Lists[_list] = [];
        _server.LookupAnswer = [new JsonObject { ["PoNumber"] = "someone else", ["name"] = Marker, ["address"] = null, ["vatNumber"] = null }];
        var (execution, _) = await RunLookupAsync(await LookupAsync(), "PO-1");
        Assert.Equal(("Failed", "sharepoint.answer_mismatch"), (execution.GetProperty("status").GetString(), execution.GetProperty("failureCode").GetString()));

        var opened = _server.Opened.Count;
        (execution, _) = await RunLookupAsync(await LookupAsync(allowReading: false), "PO-1");
        Assert.Equal("sharepoint.reading_not_allowed", execution.GetProperty("failureCode").GetString());
        Assert.Equal(opened, _server.Opened.Count);
    }
}
