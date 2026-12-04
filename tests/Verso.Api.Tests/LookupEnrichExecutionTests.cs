using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Connections;
using Verso.Rendering;

namespace Verso.Api.Tests;

/// <summary>
/// The Lookup / enrich step in a real run (ADR 0032): a database lookup sends the SELECT Verso wrote with the key as @key, an API lookup one GET; the record
/// found goes under the result field; no match, two rows and a missing key take the right output or end the run the right way; a resumed run looks up
/// again; a step without a source stays simulated; and no key or record value reaches the step result. The database and the API are fakes.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class LookupEnrichExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    /// <summary>A value that exists only in the fake database's row or the fake API's answer.</summary>
    private const string RecordMarker = "Wombat Lookup Holdings";

    /// <summary>A value that exists only in the submitted data and is the lookup key.</summary>
    private const string KeyMarker = "PO-LMARK-5522";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly CapturingPdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeDatabaseQuery _query = new() { Rows = [FakeDatabaseQuery.Row(("name", RecordMarker), ("address", "1 Synthetic Row, 0000 Nowhere"), ("vatNumber", "CY00000000Z"))] };
    private readonly FakeApiFetch _api = new() { Result = FakeApiFetch.Answer($$"""{ "name": "{{RecordMarker}}", "address": "1 Synthetic Answer Way, 0000 Nowhere", "vatNumber": "CY00000000Z" }""") };
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject FromDatabase(string missing = "fail") => new()
    {
        ["source"] = "database",
        ["databaseConnection"] = "crm-db",
        ["table"] = "dbo.Customers",
        ["matchColumn"] = "PoNumber",
        ["columns"] = "name, address",
        ["key"] = "invoice.poNumber",
        ["destination"] = "customer",
        ["missing"] = missing,
    };

    private static JsonObject FromApi(string missing = "fail") => new()
    {
        ["source"] = "api",
        ["apiConnection"] = "crm-api",
        ["path"] = "/customers/{{invoice.poNumber}}",
        ["key"] = "invoice.poNumber",
        ["destination"] = "customer",
        ["missing"] = missing,
    };

    private static JsonNode Data(JsonNode? poNumber)
    {
        var data = ExecutionTestKit.Sample.DeepClone();
        if (poNumber is null)
        {
            data["invoice"]!.AsObject().Remove("poNumber");
        }
        else
        {
            data["invoice"]!["poNumber"] = poNumber;
        }

        return data;
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id) => Kit.RunEngineAsync(id, _printer, _store, _jobs, query: _query, apiFetch: _api);

    private async Task<JsonElement> RunAsync(JsonObject config, JsonNode? data = null, bool missingToPdf = false, bool failedToPdf = false)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(lookupConfig: config, lookupMissingToPdf: missingToPdf, lookupFailedToPdf: failedToPdf);
        var id = await Kit.SubmitNewAsync(key, data ?? Data(KeyMarker));
        await RunEngineAsync(id);
        return await Kit.GetExecutionAsync(id);
    }

    /// <summary>The step result and the execution's history without the archive metadata (the test workflow archives {{customer.name}} on purpose).</summary>
    private static void AssertNoValues(JsonElement execution)
    {
        var node = JsonNode.Parse(execution.GetRawText())!;
        foreach (var document in node["documents"]!.AsArray())
        {
            (document!["archive"] as JsonObject)?.Remove("metadata");
        }

        var json = node.ToJsonString();
        Assert.DoesNotContain(RecordMarker, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyMarker, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Database_found_merges_the_row_under_the_destination()
    {
        var done = await RunAsync(FromDatabase());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_query.Requests);
        Assert.Equal("crm-db", request.ConnectionKey);
        Assert.Equal("SELECT name, address FROM dbo.Customers WHERE PoNumber = @key", request.Sql);
        Assert.Equal(KeyMarker, Assert.Single(request.Parameters, p => p.Key == "key").Value);
        Assert.Equal(2, request.MaxRows);
        Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);
        Assert.Empty(_api.Requests);

        var html = Assert.Single(_printer.Bodies);
        Assert.Contains(RecordMarker, html, StringComparison.Ordinal);
        Assert.DoesNotContain("Kestrel Logistics Ltd", html, StringComparison.Ordinal);

        var step = Step(done, "lookup");
        Assert.Equal("found", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(["source", "matched", "rows", "columns", "durationMs", "connection"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("database", result.GetProperty("source").GetString());
        Assert.True(result.GetProperty("matched").GetBoolean());
        Assert.Equal(1, result.GetProperty("rows").GetInt32());
        Assert.Equal("crm-db", result.GetProperty("connection").GetString());
        AssertNoValues(done);
    }

    // Review finding 3: the publish check trims names, so the run must too (otherwise every run fails lookup.bad_settings).
    [Fact]
    public async Task Names_with_spaces_around_them_run_as_published()
    {
        var config = FromDatabase();
        config["table"] = " dbo.Customers ";
        config["matchColumn"] = "PoNumber ";

        var done = await RunAsync(config);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("SELECT name, address FROM dbo.Customers WHERE PoNumber = @key", Assert.Single(_query.Requests).Sql);
    }

    [Fact]
    public async Task Database_two_rows_fail_not_unique_and_reject()
    {
        _query.Rows = [FakeDatabaseQuery.Row(("name", RecordMarker)), FakeDatabaseQuery.Row(("name", "Second"))];

        var done = await RunAsync(FromDatabase());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.lookup_invalid", done.GetProperty("failureCode").GetString());
        var step = Step(done, "lookup");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        Assert.Equal("lookup.not_unique", step.GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Empty(_printer.Bodies);
        AssertNoValues(done);
    }

    [Theory]
    [InlineData(null, "lookup.key_missing")]
    [InlineData("""["a"]""", "lookup.key_invalid")]
    public async Task A_missing_or_unusable_key_rejects_and_sends_nothing(string? key, string code)
    {
        var done = await RunAsync(FromDatabase(), Data(key is null ? null : JsonNode.Parse(key)));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.lookup_invalid", done.GetProperty("failureCode").GetString());
        var issue = Step(done, "lookup").GetProperty("result").GetProperty("issues")[0];
        Assert.Equal(code, issue.GetProperty("code").GetString());
        Assert.Equal("invoice.poNumber", issue.GetProperty("field").GetString());
        Assert.Empty(_query.Requests);
    }

    [Fact]
    public async Task A_missing_key_with_failed_connected_continues_there()
    {
        var config = FromDatabase();
        config["key"] = "invoice.crmId"; // not in the data (the PO number stays: the invoice template prints it)

        var done = await RunAsync(config, failedToPdf: true);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("failed", Step(done, "lookup").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task No_row_with_continue_sets_the_destination_empty_and_goes_on()
    {
        _query.Rows = [];
        var config = FromDatabase("continue");
        config["destination"] = "crm.profile"; // the invoice template needs customer.name, so the empty result goes to a field of its own

        var done = await RunAsync(config);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var step = Step(done, "lookup");
        Assert.Equal("found", step.GetProperty("outputPort").GetString());
        Assert.False(step.GetProperty("result").GetProperty("matched").GetBoolean());
        Assert.Contains("Kestrel Logistics Ltd", Assert.Single(_printer.Bodies), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_row_with_fail_rejects_lookup_not_found()
    {
        _query.Rows = [];

        var done = await RunAsync(FromDatabase("fail"));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.lookup_not_found", done.GetProperty("failureCode").GetString());
        Assert.Equal("missing", Step(done, "lookup").GetProperty("outputPort").GetString());
        Assert.Empty(_printer.Bodies);
    }

    [Fact]
    public async Task No_row_with_not_found_connected_takes_it_and_keeps_the_data()
    {
        _query.Rows = [];

        var done = await RunAsync(FromDatabase("continue"), missingToPdf: true);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("missing", Step(done, "lookup").GetProperty("outputPort").GetString());
        Assert.Contains("Kestrel Logistics Ltd", Assert.Single(_printer.Bodies), StringComparison.Ordinal); // data unchanged
    }

    [Fact]
    public async Task Api_found_merges_the_answer()
    {
        var done = await RunAsync(FromApi());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal("crm-api", request.ConnectionKey);
        Assert.Equal($"/customers/{KeyMarker}", request.Path);
        Assert.Empty(request.Query);
        Assert.Equal(64 * 1024, request.MaxResponseBytes);
        Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);
        Assert.Empty(_query.Requests);
        Assert.Contains(RecordMarker, Assert.Single(_printer.Bodies), StringComparison.Ordinal);

        var result = Step(done, "lookup").GetProperty("result");
        Assert.Equal(["source", "matched", "status", "durationMs", "responseBytes", "connection"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("api", result.GetProperty("source").GetString());
        AssertNoValues(done);
    }

    [Fact]
    public async Task Api_404_with_fail_rejects_lookup_not_found()
    {
        _api.Result = FakeApiFetch.Nothing(404);

        var done = await RunAsync(FromApi("fail"));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.lookup_not_found", done.GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task Api_503_is_retried_like_fetch()
    {
        _api.Failure = ApiFetchResult.Failure("api.server_error", retryable: true, httpStatus: 503);
        _api.FailTimes = 1;

        var key = await Kit.PublishInvoiceWorkflowAsync(lookupConfig: FromApi());
        var id = await Kit.SubmitNewAsync(key, Data(KeyMarker));
        await RunEngineAsync(id);

        Assert.Equal("Running", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.NotEmpty(_jobs.Scheduled);

        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _api.CallCount);
    }

    [Fact]
    public async Task Without_a_source_the_step_stays_simulated()
    {
        var config = new JsonObject { ["conn"] = "Microsoft Dynamics 365", ["key"] = "invoice.poNumber", ["destination"] = "customer", ["missing"] = "fail" };

        var done = await RunAsync(config);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Empty(_query.Requests);
        Assert.Empty(_api.Requests);
        var result = Step(done, "lookup").GetProperty("result");
        Assert.True(result.GetProperty("simulated").GetBoolean());
        Assert.False(result.GetProperty("lookedUp").GetBoolean());
        Assert.Contains("Kestrel Logistics Ltd", Assert.Single(_printer.Bodies), StringComparison.Ordinal);
    }

    // Review finding 1: inside a For each loop or a Parallel branches path, an unconnected 'failed' or 'missing' must end the run as on the main path,
    // and a connected one must continue there.
    [Theory]
    [InlineData("in-loop", "rows2", "data.lookup_invalid")]
    [InlineData("in-loop", "none", "data.lookup_not_found")]
    [InlineData("branch-b", "rows2", "data.lookup_invalid")]
    [InlineData("branch-b", "none", "data.lookup_not_found")]
    public async Task Inside_a_loop_or_branch_an_unconnected_failed_or_missing_rejects(string at, string rows, string code)
    {
        _query.Rows = rows == "none" ? [] : [FakeDatabaseQuery.Row(("name", "A")), FakeDatabaseQuery.Row(("name", "B"))];
        var key = at == "in-loop"
            ? await Kit.PublishInvoiceWorkflowAsync(lookupConfig: FromDatabase("fail"), lookupAt: at, forEachConfig: new JsonObject { ["field"] = "lines", ["mode"] = "each", ["item"] = "line" })
            : await Kit.PublishInvoiceWorkflowAsync(lookupConfig: FromDatabase("fail"), lookupAt: at, parallelBranches: true, joinBranches: true);
        var id = await Kit.SubmitNewAsync(key, Data(KeyMarker));

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task Inside_a_loop_a_connected_not_found_continues_there()
    {
        _query.Rows = [];
        var key = await Kit.PublishInvoiceWorkflowAsync(lookupConfig: FromDatabase("fail"), lookupAt: "in-loop", lookupMissingToPdf: true,
            forEachConfig: new JsonObject { ["field"] = "lines", ["mode"] = "each", ["item"] = "line" });
        var id = await Kit.SubmitNewAsync(key, Data(KeyMarker));

        await RunEngineAsync(id);

        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(3, _printer.Bodies.Count);
    }

    private async Task<Guid> AwaitingApprovalAsync()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(lookupConfig: FromDatabase(), approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var id = await Kit.SubmitNewAsync(key, Data(KeyMarker));
        await RunEngineAsync(id);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        using var approver = fixture.Factory.CreateClientAs("dev.operator");
        using var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = "ok" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return id;
    }

    [Fact]
    public async Task A_resumed_run_looks_up_again_and_the_document_uses_the_record()
    {
        var id = await AwaitingApprovalAsync();
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(2, _query.CallCount);
        Assert.Contains(RecordMarker, Assert.Single(_printer.Bodies), StringComparison.Ordinal);
        Assert.Equal(1, Step(done, "lookup").GetProperty("attempt").GetInt32()); // restored, not run again as a step
    }

    [Fact]
    public async Task A_resumed_run_whose_record_is_gone_fails_lookup_restore()
    {
        var id = await AwaitingApprovalAsync();
        _query.Rows = [];
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal(2, _query.CallCount);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("lookup.restore", done.GetProperty("failureCode").GetString());
        Assert.Equal("Succeeded", Step(done, "lookup").GetProperty("status").GetString());
        Assert.Empty(_printer.Bodies);
    }

    /// <summary>Stands in for Chromium and keeps the HTML of every print (header, body and footer), so a test can see which values the document used.</summary>
    private sealed class CapturingPdfPrinter : IPdfPrinter
    {
        private readonly List<string> _bodies = [];

        public IReadOnlyList<string> Bodies
        {
            get
            {
                lock (_bodies)
                {
                    return [.. _bodies];
                }
            }
        }

        public Task<PdfOutput> PrintAsync(PrintDocument document, CancellationToken cancellationToken)
        {
            lock (_bodies)
            {
                _bodies.Add(document.HeaderTemplate + document.BodyHtml + document.FooterTemplate);
            }

            return Task.FromResult(new PdfOutput(Encoding.ASCII.GetBytes($"%PDF-1.7\n% fake {Guid.NewGuid():N}\n%%EOF\n"), 0, 1));
        }
    }
}
