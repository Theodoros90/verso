using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Connections;
using Verso.Application.Ingestion;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The ERP connector (ADR 0096): the Worker's scheduled poll against a fake API, the requests it makes for each system, the runs it starts (one per new
/// record), what it skips and how it fails. Synthetic records only; no ERP is contacted. Each test uses its own connection key, so the fake's requests for
/// that key belong to the test's own workflow.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ErpInputTests : IDisposable
{
    private readonly MigratedDatabaseFixture _fixture;
    private readonly HttpClient _client;
    private readonly ExecutionTestKit _kit;
    private readonly RecordingExecutionJobs _jobs = new();

    public ErpInputTests(MigratedDatabaseFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Factory.CreateClient();
        _kit = new ExecutionTestKit(fixture.Factory, _client);
    }

    public void Dispose() => _client.Dispose();

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    /// <summary>Answers each request by its path (and records it); other tests' workflows in the shared database get an empty list.</summary>
    private sealed class FakeErp(string connection, Func<ApiFetchRequest, ApiFetchResult> answer) : IApiFetch
    {
        public Func<ApiFetchRequest, ApiFetchResult> Answer { get; set; } = answer;

        public List<ApiFetchRequest> Requests { get; } = [];

        public Task<ApiFetchResult> RunAsync(ApiFetchRequest request, CancellationToken ct)
        {
            if (request.ConnectionKey != connection)
            {
                return Task.FromResult(ApiFetchResult.Failure("api.unreachable", retryable: true));
            }

            Requests.Add(request);
            return Task.FromResult(Answer(request));
        }
    }

    private static string UniqueConnection() => $"erp-{Guid.NewGuid():N}"[..20];

    private static JsonObject Trigger(string connection, string system = ErpInputSettings.Dynamics, string path = "/companies(1)/salesInvoices", string filter = "", string query = "", string listPath = "", string keyFields = "id", int maxRecords = 100, string cron = "* * * * *") => new()
    {
        ["id"] = "trigger", ["type"] = "erp-connector", ["title"] = "ERP connector", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject
        {
            ["system"] = system, ["connection"] = connection, ["path"] = path, ["filter"] = filter, ["query"] = query, ["listPath"] = listPath, ["keyFields"] = keyFields,
            ["includeLines"] = true, ["cron"] = cron, ["tz"] = "UTC", ["maxRecords"] = maxRecords, ["timeoutSeconds"] = 20,
        },
    };

    private static ApiFetchResult List(params string[] records) => FakeApiFetch.Answer($$"""{ "@odata.context": "x", "value": [ {{string.Join(',', records)}} ] }""");

    private async Task<ErpPassResult> PollAsync(FakeErp erp, int minutes = 0)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var polling = new ErpPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), erp, new ErpInputOptions(), _jobs, new ShiftedClock(TimeSpan.FromMinutes(minutes)), NullLoggerFactory.Instance);
        return await polling.RunOnceAsync(CancellationToken.None);
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        _kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<List<string>> AuditAsync(string action, string workflowKey) =>
        _kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(workflowKey)).Select(a => a.Details ?? "").ToListAsync());

    private Task<ErpWatch> WatchAsync(string workflowKey) => _kit.WithDbAsync(db => db.ErpWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));

    private static string Query(ApiFetchRequest request, string name) => request.Query.Single(q => q.Key == name).Value;

    [Fact]
    public async Task A_due_poll_asks_for_the_list_and_starts_one_run_per_record()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, filter: "status eq 'Open' and postingDate ge {{today-7}}", query: "$expand = salesInvoiceLines"));
        var erp = new FakeErp(connection, _ => List("""{ "@odata.etag": "W/1", "id": "a-1", "customerName": "Synthetic Customer A" }""", """{ "id": "a-2", "customerName": "Synthetic Customer B" }"""));

        await PollAsync(erp);              // first sight: schedules the first poll, asks nothing
        Assert.Empty(erp.Requests);
        await PollAsync(erp, 2);

        var request = Assert.Single(erp.Requests);
        Assert.True(request.Scheduled); // so the connection's reading switch is needed
        Assert.Equal("/companies(1)/salesInvoices", request.Path);
        Assert.Equal("200", Query(request, "$top"));
        Assert.Equal("salesInvoiceLines", Query(request, "$expand"));
        Assert.Matches(@"^status eq 'Open' and postingDate ge \d{4}-\d\d-\d\d$", Query(request, "$filter"));
        Assert.Equal(TimeSpan.FromSeconds(20), request.Timeout);

        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(ErpInputUser.ActorId, r.SubmittedBy));
        var first = runs.Single(r => r.IdempotencyKey == ErpInputKeys.RunKey(connection, "/companies(1)/salesInvoices", ["id"], ["a-1"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "record": { "id": "a-1", "customerName": "Synthetic Customer A" } }"""), JsonNode.Parse(first.InputPayload)));
        Assert.Equal(2, _jobs.Enqueued.Count(id => runs.Any(r => r.Id == id)));

        var received = Assert.Single(await AuditAsync(ErpPolling.Actions.ErpRecordsReceived, workflowKey));
        Assert.Contains("\"runs\":2", received, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic Customer", received, StringComparison.Ordinal);
        Assert.DoesNotContain("a-1", received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_record_that_already_started_a_run_never_starts_another()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var erp = new FakeErp(connection, _ => List("""{ "id": "a-1", "name": "First" }"""));

        await PollAsync(erp);
        await PollAsync(erp, 2);
        erp.Answer = _ => List("""{ "id": "a-1", "name": "Renamed" }""", """{ "id": "a-2", "name": "Second" }""", """{ "id": "a-2", "name": "Second" }""");
        await PollAsync(erp, 4);

        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.Contains("\"First\"", runs[0].InputPayload, StringComparison.Ordinal); // the first run keeps the values it started with
    }

    [Fact]
    public async Task Two_connectors_each_start_a_run_for_the_same_record_and_never_again()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishWithInputsAsync(
            ExecutionTestKit.As(Trigger(connection), "open"), ExecutionTestKit.As(Trigger(connection, filter: "status eq 'Paid'"), "paid"));
        var erp = new FakeErp(connection, _ => List("""{ "id": "a-1" }"""));

        await PollAsync(erp);
        await PollAsync(erp, 2);
        await PollAsync(erp, 4);

        Assert.Equal(4, erp.Requests.Count);
        var starts = await _kit.StartsAsync(workflowKey, "erp-connector");
        Assert.Equal(["open", "paid"], starts.Select(s => s.NodeId));
        Assert.Equal(2, starts.Select(s => s.Key).Distinct().Count());
    }

    [Fact]
    public async Task NetSuite_reads_each_new_record_once_with_one_sign_in()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, ErpInputSettings.NetSuite, "/services/rest/record/v1/invoice", "lastModifiedDate ON_OR_AFTER \"{{today | M/d/yyyy}}\"", keyFields: ""));
        var erp = new FakeErp(connection, request => request.Path.EndsWith("/invoice", StringComparison.Ordinal)
            ? FakeApiFetch.Answer("""{ "links": [], "items": [ { "id": "107", "links": [] }, { "id": "108", "links": [] } ], "hasMore": false }""")
            : request.Path.EndsWith("/108", StringComparison.Ordinal) ? FakeApiFetch.Nothing()
            : FakeApiFetch.Answer("""{ "id": "107", "tranId": "INV-107", "links": [] }"""));

        await PollAsync(erp);
        await PollAsync(erp, 2);

        Assert.Equal(["/services/rest/record/v1/invoice", "/services/rest/record/v1/invoice/107", "/services/rest/record/v1/invoice/108"], erp.Requests.Select(r => r.Path));
        Assert.Equal("1000", Query(erp.Requests[0], "limit"));
        Assert.Matches("^lastModifiedDate ON_OR_AFTER \"\\d{1,2}/\\d{1,2}/\\d{4}\"$", Query(erp.Requests[0], "q"));
        Assert.Equal("true", Query(erp.Requests[1], "expandSubResources"));
        Assert.NotNull(erp.Requests[0].Token);
        Assert.All(erp.Requests, r => Assert.Same(erp.Requests[0].Token, r.Token));
        var run = Assert.Single(await RunsAsync(workflowKey)); // 108 was deleted since it was listed
        Assert.Contains("INV-107", run.InputPayload, StringComparison.Ordinal);
        Assert.Contains("record.not_found", Assert.Single(await AuditAsync(ErpPolling.Actions.ErpRecordsSkipped, workflowKey)), StringComparison.Ordinal);

        await PollAsync(erp, 4);
        Assert.Equal(1, erp.Requests.Count(r => r.Path.EndsWith("/107", StringComparison.Ordinal))); // known: not read again
    }

    [Fact]
    public async Task Another_system_is_read_as_configured_and_SAP_keys_may_have_several_fields()
    {
        var other = UniqueConnection();
        var otherKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(other, ErpInputSettings.Other, "/api/invoices", query: "since = {{today-1 | yyyyMMdd}}\nlimit = 50", listPath: "data.items", keyFields: "header.id"));
        var otherErp = new FakeErp(other, _ => FakeApiFetch.Answer("""{ "data": { "items": [ { "header": { "id": 7 } } ] } }"""));
        await PollAsync(otherErp);
        await PollAsync(otherErp, 2);
        Assert.Equal(["since", "limit"], otherErp.Requests[0].Query.Select(q => q.Key)); // nothing added by Verso
        Assert.Matches(@"^\d{8}$", Query(otherErp.Requests[0], "since"));
        Assert.Single(await RunsAsync(otherKey));

        var sap = UniqueConnection();
        var sapKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(sap, ErpInputSettings.Sap, "/sap/opu/odata/sap/API/Docs", keyFields: "Company, Doc"));
        var sapErp = new FakeErp(sap, _ => FakeApiFetch.Answer("""{ "d": { "results": [ { "__metadata": {}, "Company": "10", "Doc": "1" }, { "Company": "20", "Doc": "1" } ] } }"""));
        await PollAsync(sapErp);
        await PollAsync(sapErp, 2);
        var runs = await RunsAsync(sapKey);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.DoesNotContain("__metadata", r.InputPayload, StringComparison.Ordinal));
    }

    [Fact]
    public async Task More_records_than_the_limit_wait_for_the_next_poll()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, maxRecords: 2));
        var erp = new FakeErp(connection, _ => List("""{ "id": 1 }""", """{ "id": 2 }""", """{ "id": 3 }"""));

        await PollAsync(erp);
        await PollAsync(erp, 2);
        Assert.Equal(2, (await RunsAsync(workflowKey)).Count);
        Assert.True((await WatchAsync(workflowKey)).LastTruncated);

        await PollAsync(erp, 4);
        Assert.Equal(3, (await RunsAsync(workflowKey)).Count);
        Assert.False((await WatchAsync(workflowKey)).LastTruncated);
    }

    [Fact]
    public async Task Records_without_a_usable_key_are_skipped_and_audited_by_count_only()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var erp = new FakeErp(connection, _ => List("""{ "id": null, "name": "No key" }""", """{ "id": 7 }"""));

        await PollAsync(erp);
        await PollAsync(erp, 2);

        Assert.Single(await RunsAsync(workflowKey));
        var skipped = Assert.Single(await AuditAsync(ErpPolling.Actions.ErpRecordsSkipped, workflowKey));
        Assert.Contains("\"records\":1", skipped, StringComparison.Ordinal);
        Assert.Contains("record.key_unusable", skipped, StringComparison.Ordinal);
        Assert.DoesNotContain("No key", skipped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_ERP_is_audited_once_per_outage_and_recovers_on_its_own()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var erp = new FakeErp(connection, _ => ApiFetchResult.Failure("api.unreachable", true));

        await PollAsync(erp);
        await PollAsync(erp, 2);
        await PollAsync(erp, 4);

        Assert.Equal(2, erp.Requests.Count);
        var watch = await WatchAsync(workflowKey);
        Assert.Equal("api.unreachable", watch.LastCode);
        Assert.NotNull(watch.FailingSince);
        Assert.Single(await AuditAsync(ErpPolling.Actions.ErpPollFailed, workflowKey));

        erp.Answer = _ => List("""{ "id": 1 }""");
        await PollAsync(erp, 6);
        Assert.Single(await RunsAsync(workflowKey));
        Assert.Null((await WatchAsync(workflowKey)).LastCode);
    }

    public static TheoryData<string, string> WrongAnswers => new()
    {
        { "404", "erpinput.path_not_found" },
        { """{ "items": [] }""", "erpinput.list_not_found" },
        { """{ "value": [ { "number": 1 }, { "number": 2 } ] }""", "erpinput.key_fields_missing" },
    };

    [Theory]
    [MemberData(nameof(WrongAnswers))]
    public async Task An_answer_that_does_not_fit_the_settings_fails_the_poll(string answer, string code)
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var erp = new FakeErp(connection, _ => answer == "404" ? FakeApiFetch.Nothing() : FakeApiFetch.Answer(answer));

        await PollAsync(erp);
        await PollAsync(erp, 2);

        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Equal(code, (await WatchAsync(workflowKey)).LastCode);
    }

    [Fact]
    public async Task An_empty_list_is_a_good_poll()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var erp = new FakeErp(connection, _ => List());

        await PollAsync(erp);
        await PollAsync(erp, 2);

        Assert.Single(erp.Requests);
        Assert.Null((await WatchAsync(workflowKey)).LastCode);
    }

    [Fact]
    public async Task A_missed_time_is_skipped_and_a_deactivated_workflow_is_not_polled()
    {
        var connection = UniqueConnection();
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection));
        var erp = new FakeErp(connection, _ => List("""{ "id": 1 }"""));

        await PollAsync(erp);
        await PollAsync(erp, 30); // long past: rescheduled, not caught up
        Assert.Empty(erp.Requests);
        await PollAsync(erp, 32);
        Assert.Single(erp.Requests);

        var workflowId = await _kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());
        using (var deactivate = await _client.PostAsync(new Uri($"/api/v1/workflows/{workflowId}/deactivate", UriKind.Relative), null))
        {
            Assert.True(deactivate.IsSuccessStatusCode, $"deactivate: {deactivate.StatusCode}");
        }

        await PollAsync(erp, 34);
        Assert.Single(erp.Requests);
    }

    [Fact]
    public async Task Publishing_audits_what_the_Worker_will_read_and_when()
    {
        var connection = UniqueConnection();
        await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(connection, ErpInputSettings.Sap, "/Docs", "Status eq 'A'", keyFields: "Company, Doc", cron: "*/15 7-18 * * 1-5"));

        var published = Assert.Single(await _kit.WithDbAsync(db => db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == "WorkflowPublished" && a.Details!.Contains(connection)).Select(a => a.Details!).ToListAsync()));
        using var details = JsonDocument.Parse(published);
        var poll = Assert.Single(details.RootElement.GetProperty("erpPolls").EnumerateArray());
        Assert.Equal("sap-s4hana", poll.GetProperty("system").GetString());
        Assert.Equal("/Docs", poll.GetProperty("path").GetString());
        Assert.Equal("Status eq 'A'", poll.GetProperty("filter").GetString());
        Assert.Equal(["Company", "Doc"], poll.GetProperty("keyFields").EnumerateArray().Select(k => k.GetString()!));
        Assert.Equal("*/15 7-18 * * 1-5", poll.GetProperty("cron").GetString());
    }
}
