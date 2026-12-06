using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Executions;
using Verso.Rendering;

namespace Verso.Api.Tests;

/// <summary>
/// The Deduplicate step in a real run (ADR 0033): the first run with a key takes Unique, a later one Duplicate; a run that ends Rejected gives its
/// key back; a missing key rejects; Current batch compares the items of one loop and forgets them after the run; keys are per workflow; a resumed run
/// keeps its own key, and fails when another run took it meanwhile; a step without a mode stays simulated; no key value reaches the step result.
/// Synthetic data only; every test uses its own invoice number, so tests never share keys.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DeduplicateExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    /// <summary>The sample lines have the units kWh, month, month: the third repeats the second.</summary>
    private static readonly string[] UnitsOutcome = ["unique", "unique", "duplicate"];

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Real(string scope = "across-runs", string key = "invoice.number") => new()
    {
        ["mode"] = "real", ["key"] = key, ["scope"] = scope, ["retention"] = "30d",
    };

    /// <summary>The sample invoice with its own number (the business key), so no other test has seen it.</summary>
    private static (JsonNode Data, string Number) Invoice()
    {
        var number = "INV-DEDUP-" + Guid.NewGuid().ToString("N")[..10];
        var data = ExecutionTestKit.Sample.DeepClone();
        data["invoice"]!["number"] = number;
        return (data, number);
    }

    private static JsonElement Step(JsonElement execution, string nodeId, int iteration = 0) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId
            && (!s.TryGetProperty("iteration", out var i) || i.ValueKind != JsonValueKind.Number || i.GetInt32() == iteration));

    private Task RunEngineAsync(Guid id) => Kit.RunEngineAsync(id, _printer, _store, _jobs);

    private async Task<JsonElement> RunAsync(string workflowKey, JsonNode data)
    {
        var id = await Kit.SubmitNewAsync(workflowKey, data);
        await RunEngineAsync(id);
        return await Kit.GetExecutionAsync(id);
    }

    private Task<int> KeysOfAsync(Guid executionId) => Kit.WithDbAsync(db => db.DedupKeys.CountAsync(k => k.ExecutionId == executionId));

    [Fact]
    public async Task The_first_run_with_a_key_is_unique_and_a_later_one_a_duplicate()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real());
        var (data, _) = Invoice();

        var first = await RunAsync(key, data);
        var second = await RunAsync(key, data);

        Assert.Equal("Succeeded", first.GetProperty("status").GetString());
        Assert.Equal("unique", Step(first, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal("Succeeded", second.GetProperty("status").GetString()); // an unconnected Duplicate ends the path, not as Rejected
        Assert.Equal("duplicate", Step(second, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal(1, _printer.Calls);
        Assert.Equal(1, await KeysOfAsync(first.GetProperty("id").GetGuid())); // a Succeeded run keeps its across-runs key
    }

    [Fact]
    public async Task Another_key_is_unique_and_the_same_key_in_another_workflow_is_unique()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real());
        var other = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real());
        var (data, _) = Invoice();
        var (otherData, _) = Invoice();

        Assert.Equal("unique", Step(await RunAsync(key, data), "dedup").GetProperty("outputPort").GetString());
        Assert.Equal("unique", Step(await RunAsync(key, otherData), "dedup").GetProperty("outputPort").GetString());
        Assert.Equal("unique", Step(await RunAsync(other, data), "dedup").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task A_duplicate_connected_continues_there()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real(), dedupDuplicateToPdf: true);
        var (data, _) = Invoice();

        await RunAsync(key, data);
        var second = await RunAsync(key, data);

        Assert.Equal("duplicate", Step(second, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal(2, _printer.Calls);
    }

    [Fact]
    public async Task A_rejected_run_gives_its_key_back_so_fixed_data_passes()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real());
        var (data, _) = Invoice();
        var broken = data.DeepClone();
        broken["customer"]!.AsObject().Remove("vatNumber"); // passes the step, then can't make a complete document

        var rejected = await RunAsync(key, broken);
        var fixedRun = await RunAsync(key, data);

        Assert.Equal("Rejected", rejected.GetProperty("status").GetString());
        Assert.Equal("unique", Step(rejected, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal(0, await KeysOfAsync(rejected.GetProperty("id").GetGuid()));
        Assert.Equal("Succeeded", fixedRun.GetProperty("status").GetString());
        Assert.Equal("unique", Step(fixedRun, "dedup").GetProperty("outputPort").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("list")]
    [InlineData("group")]
    public async Task A_missing_or_unusable_key_rejects_dedup_key_invalid(string? kind)
    {
        // invoice.reference is not in the sample (the invoice number itself must stay: Validate needs it).
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real(key: "invoice.reference"));
        var (data, _) = Invoice();
        var invoice = data["invoice"]!.AsObject();
        switch (kind)
        {
            case null: break;
            case "list": invoice["reference"] = new JsonArray("A", "B"); break;
            default: invoice["reference"] = new JsonObject { ["a"] = 1 }; break;
        }

        var done = await RunAsync(key, data);

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.dedup_key_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal(0, await KeysOfAsync(done.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task A_missing_key_with_failed_connected_continues_there()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real(key: "invoice.reference"), dedupFailedToPdf: true);
        var (data, _) = Invoice();

        var done = await RunAsync(key, data);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("failed", Step(done, "dedup").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task Current_batch_compares_the_items_of_one_loop_and_forgets_them_after_the_run()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real("current-batch", "line.unit"), dedupAt: "in-loop",
            forEachConfig: new JsonObject { ["field"] = "lines", ["mode"] = "each", ["item"] = "line" });
        var (data, _) = Invoice(); // units: kWh, month, month

        var first = await RunAsync(key, data);
        var second = await RunAsync(key, data);

        Assert.Equal("Succeeded", first.GetProperty("status").GetString());
        Assert.Equal(UnitsOutcome,
            Enumerable.Range(1, 3).Select(i => Step(first, "dedup", i).GetProperty("outputPort").GetString()!).ToArray());
        Assert.Equal(0, await KeysOfAsync(first.GetProperty("id").GetGuid())); // batch keys go when the run is over
        Assert.Equal(UnitsOutcome,
            Enumerable.Range(1, 3).Select(i => Step(second, "dedup", i).GetProperty("outputPort").GetString()!).ToArray());
        Assert.Equal(4, _printer.Calls);
    }

    [Fact]
    public async Task A_step_without_a_mode_stays_simulated()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: new JsonObject
        {
            ["key"] = "invoice.number", ["scope"] = "across-runs", ["retention"] = "30d", ["preview"] = "unique",
        });
        var (data, _) = Invoice();

        var first = await RunAsync(key, data);
        var second = await RunAsync(key, data);

        var result = Step(second, "dedup").GetProperty("result");
        Assert.Equal("unique", Step(second, "dedup").GetProperty("outputPort").GetString());
        Assert.True(result.GetProperty("simulated").GetBoolean());
        Assert.False(result.GetProperty("checkedAgainstStore").GetBoolean());
        Assert.Equal(0, await KeysOfAsync(first.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task The_step_result_never_holds_the_key_value()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real());
        var (data, number) = Invoice();

        var done = await RunAsync(key, data);

        var step = Step(done, "dedup");
        var text = step.GetProperty("result").GetRawText();
        Assert.DoesNotContain(number, text, StringComparison.Ordinal);
        using var result = JsonDocument.Parse(text);
        Assert.Equal("real", result.RootElement.GetProperty("mode").GetString());
        Assert.Equal("across-runs", result.RootElement.GetProperty("scope").GetString());
        Assert.Equal("unique", result.RootElement.GetProperty("outcome").GetString());
        var events = await Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == done.GetProperty("id").GetGuid()).Select(e => e.Data).ToListAsync());
        Assert.DoesNotContain(events, e => e != null && e.Contains(number, StringComparison.Ordinal));
    }

    private async Task<(string WorkflowKey, Guid Id, JsonNode Data)> AwaitingApprovalAsync()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(dedupConfig: Real(), approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var (data, _) = Invoice();
        var id = await Kit.SubmitNewAsync(key, data);
        await RunEngineAsync(id);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        return (key, id, data);
    }

    private async Task ApproveAsync(Guid id)
    {
        using var approver = fixture.Factory.CreateClientAs("dev.operator");
        using var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = "ok" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task A_resumed_run_keeps_its_own_key()
    {
        var (key, id, data) = await AwaitingApprovalAsync();
        var meanwhile = await RunAsync(key, data); // another run while the first waits: the key is the first one's

        await ApproveAsync(id);
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("duplicate", Step(meanwhile, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("unique", Step(done, "dedup").GetProperty("outputPort").GetString());
        Assert.Equal(1, await KeysOfAsync(id));
    }

    // Review finding 2: a run that fails on resume before its Deduplicate step is reached again must still give its key back at once,
    // or the corrected resubmission is taken as a duplicate until the hourly clean-up.
    [Fact]
    public async Task A_run_that_fails_on_resume_before_reaching_the_step_gives_its_key_back()
    {
        var query = new FakeDatabaseQuery { Rows = [FakeDatabaseQuery.Row(("name", "Synthetic CRM row"))] };
        var key = await Kit.PublishInvoiceWorkflowAsync(
            queryConfig: new JsonObject
            {
                ["connection"] = "crm-db", ["sql"] = "SELECT name FROM customers WHERE po_number = @po", ["parameters"] = "po = invoice.poNumber",
                ["resultName"] = "crm", ["maxRows"] = 1, ["timeoutSeconds"] = 20,
            },
            dedupConfig: Real(), dedupAt: "after-query",
            approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var (data, _) = Invoice();
        var id = await Kit.SubmitNewAsync(key, data);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, query: query);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(1, await KeysOfAsync(id));

        query.Rows = []; // the row is gone: reading it again on resume fails the run (query.restore) before the Deduplicate step is restored
        await ApproveAsync(id);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, query: query);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("query.restore", done.GetProperty("failureCode").GetString());
        Assert.Equal(0, await KeysOfAsync(id));
    }

    [Fact]
    public async Task A_resumed_run_whose_key_another_run_took_fails_dedup_restore()
    {
        var (key, id, data) = await AwaitingApprovalAsync();
        // The key was given back (as when the run had failed) and another run took it before this one resumed.
        await Kit.WithDbAsync(async db => await db.DedupKeys.Where(k => k.ExecutionId == id).ExecuteDeleteAsync());
        var taker = await RunAsync(key, data);
        Assert.Equal("unique", Step(taker, "dedup").GetProperty("outputPort").GetString());

        await ApproveAsync(id);
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("dedup.restore", done.GetProperty("failureCode").GetString());
        Assert.Equal(1, await KeysOfAsync(taker.GetProperty("id").GetGuid()));
    }
}
