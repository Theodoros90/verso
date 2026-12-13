using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Call stored procedure step in a real run (ADR 0039, engine side). A procedure that only reads behaves like Query database: it goes through the query
/// service as a stored-procedure command, its first result is merged under the result name, no rows takes 'not-found', and a resumed run calls it again. One that
/// changes data behaves like Write to database: it goes through the write service, is never retried automatically and never repeated, a step found Running fails
/// <c>procedure.outcome_unknown</c>, the run's data is not changed, and each call is audited. The databases are fakes; the real runners are covered by DatabaseProcedureTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class CallProcedureExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    /// <summary>A value that exists only in the submitted data and is used as a parameter.</summary>
    private const string ParameterMarker = "PO-SPMARK-7731";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeDatabaseWrite _write = new();
    private readonly FakeDatabaseQuery _query = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Reads(string procedure = "dbo.GetAccountSummary") => new()
    {
        ["connection"] = "core-db",
        ["procedure"] = procedure,
        ["effect"] = "reads",
        ["parameters"] = "ref = invoice.poNumber\nnum = invoice.number",
        ["resultName"] = "account",
        ["maxRows"] = 5,
        ["timeoutSeconds"] = 20,
    };

    private static JsonObject Changes() => new()
    {
        ["connection"] = "core-db",
        ["procedure"] = "billing.MarkInvoiceSent",
        ["effect"] = "changes",
        ["parameters"] = "ref = invoice.poNumber\nnum = invoice.number",
        ["timeoutSeconds"] = 30,
    };

    private static JsonNode Data(string? poNumber = ParameterMarker)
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

    private static JsonElement Step(JsonElement execution, string nodeId, int iteration = 0) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId && s.GetProperty("iteration").GetInt32() == iteration);

    private Task RunEngineAsync(Guid id, CancellationToken ct = default) =>
        Kit.RunEngineAsync(id, _printer, _store, _jobs, ct: ct, query: _query, write: _write);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, JsonNode? data = null, bool notFoundToPdf = false)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(procedureConfig: config, procedureNotFoundToPdf: notFoundToPdf);
        var id = await Kit.SubmitNewAsync(key, data ?? Data());
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private Task<List<string>> EventTypesAsync(Guid id) =>
        Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == id).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync());

    private Task<List<string?>> ProcedureAuditAsync(Guid id) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "StoredProcedureExecuted").Select(a => a.Details).ToListAsync());

    [Fact]
    public async Task Reads_calls_the_procedure_through_the_query_service_and_merges_its_rows()
    {
        _query.Rows = [FakeDatabaseQuery.Row(("balance", 1200.5m), ("currency", "EUR"))];

        var (id, done) = await RunAsync(Reads());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_query.Requests);
        Assert.True(request.Procedure);
        Assert.Equal("core-db", request.ConnectionKey);
        Assert.Equal("dbo.GetAccountSummary", request.Sql);
        Assert.Equal(ParameterMarker, request.Parameters["ref"]);
        Assert.Equal("INV-2026-003901", request.Parameters["num"]);
        Assert.Equal(5, request.MaxRows);
        Assert.Equal(TimeSpan.FromSeconds(20), request.Timeout);
        Assert.Equal(0, _write.CallCount);

        var step = Step(done, "proc");
        Assert.Equal("found", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(["effect", "rows", "columns", "truncated", "durationMs", "connection", "procedure"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("reads", result.GetProperty("effect").GetString());
        Assert.Equal(1, result.GetProperty("rows").GetInt32());
        Assert.Equal("dbo.GetAccountSummary", result.GetProperty("procedure").GetString());
        Assert.Empty(await ProcedureAuditAsync(id)); // only a call that changes data is audited per call
        Assert.DoesNotContain(ParameterMarker, step.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("1200.5", step.GetRawText(), StringComparison.Ordinal); // a row value is in the run data, never in the step result
    }

    [Fact]
    public async Task Reads_with_no_rows_takes_not_found()
    {
        _query.Rows = [];

        var (_, done) = await RunAsync(Reads(), notFoundToPdf: true);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("not-found", Step(done, "proc").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task Missing_parameter_rejects_without_calling_the_database()
    {
        var (_, done) = await RunAsync(Reads(), Data(poNumber: null));

        Assert.Equal(0, _query.CallCount);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.procedure_invalid", done.GetProperty("failureCode").GetString());
        var step = Step(done, "proc");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        var issue = Assert.Single(step.GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("query.parameter_missing", issue.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Changes_calls_the_write_service_once_audits_it_and_leaves_the_data_unchanged()
    {
        var (id, done) = await RunAsync(Changes());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(0, _query.CallCount);
        var request = Assert.Single(_write.Requests);
        Assert.True(request.Procedure);
        Assert.Equal("billing.MarkInvoiceSent", request.Sql);
        Assert.Equal(ParameterMarker, request.Parameters["ref"]);
        Assert.Equal(TimeSpan.FromSeconds(30), request.Timeout);

        var step = Step(done, "proc");
        Assert.Equal("done", step.GetProperty("outputPort").GetString());
        Assert.Equal(["effect", "durationMs", "connection", "procedure"], step.GetProperty("result").EnumerateObject().Select(p => p.Name));

        var details = Assert.Single(await ProcedureAuditAsync(id));
        using var audit = JsonDocument.Parse(details!);
        Assert.Equal(["executionId", "nodeId", "iteration", "connection", "procedure"], audit.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("billing.MarkInvoiceSent", audit.RootElement.GetProperty("procedure").GetString());
        Assert.DoesNotContain(ParameterMarker, details!, StringComparison.Ordinal);
        Assert.DoesNotContain(ParameterMarker, done.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("Kestrel Logistics Ltd", Assert.Single(done.GetProperty("documents").EnumerateArray()).GetProperty("archive").GetProperty("metadata").GetProperty("Customer").GetString());
    }

    [Fact]
    public async Task A_failed_change_is_never_retried_and_not_audited()
    {
        _write.Failure = DatabaseWriteResult.Failure("db.timeout", outcomeUnknown: true);

        var (id, done) = await RunAsync(Changes());

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("db.timeout", done.GetProperty("failureCode").GetString());
        Assert.Contains("outcome is unknown", done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, _write.CallCount);
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));
        Assert.Empty(await ProcedureAuditAsync(id));
        Assert.Equal(0, _printer.Calls);
    }

    [Fact]
    public async Task A_change_step_found_running_is_not_called_again()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(procedureConfig: Changes());
        var id = await Kit.SubmitNewAsync(key, Data());
        var now = DateTimeOffset.UtcNow;
        await Kit.WithDbAsync(async db =>
        {
            await db.ExecutionSteps.Where(s => s.ExecutionId == id && s.NodeId == "trigger").ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, StepStatus.Succeeded).SetProperty(x => x.OutputPort, "out").SetProperty(x => x.Attempt, 1)
                .SetProperty(x => x.StartedAt, now.AddSeconds(-30)).SetProperty(x => x.CompletedAt, now.AddSeconds(-30)));
            await db.ExecutionSteps.Where(s => s.ExecutionId == id && s.NodeId == "validate").ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, StepStatus.Succeeded).SetProperty(x => x.OutputPort, "valid").SetProperty(x => x.Attempt, 1)
                .SetProperty(x => x.StartedAt, now.AddSeconds(-29)).SetProperty(x => x.CompletedAt, now.AddSeconds(-29)));
            await db.ExecutionSteps.Where(s => s.ExecutionId == id && s.NodeId == "proc").ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, StepStatus.Running).SetProperty(x => x.Attempt, 1).SetProperty(x => x.StartedAt, now.AddSeconds(-28)));
            return await db.Executions.Where(e => e.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, ExecutionStatus.Running).SetProperty(e => e.StartedAt, now.AddSeconds(-30))
                .SetProperty(e => e.LockedUntil, now.AddSeconds(-1)));
        });

        await RunEngineAsync(id);

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal(0, _write.CallCount);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("procedure.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Contains("Check the database before retrying", failed.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task Shutdown_during_a_change_leaves_it_running_and_the_next_run_fails_unknown()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(procedureConfig: Changes());
        var id = await Kit.SubmitNewAsync(key, Data());
        using var shutdown = new CancellationTokenSource();
        _write.During = (_, _) => shutdown.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunEngineAsync(id, ct: shutdown.Token));
        _write.During = null;

        Assert.Equal("Running", Step(await Kit.GetExecutionAsync(id), "proc").GetProperty("status").GetString());

        await RunEngineAsync(id);

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("procedure.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Equal(1, _write.CallCount);
    }

    [Fact]
    public async Task Resume_after_approval_calls_a_reading_procedure_again_and_does_not_repeat_a_change()
    {
        _query.Rows = [FakeDatabaseQuery.Row(("balance", 10))];
        var reading = await Kit.PublishInvoiceWorkflowAsync(procedureConfig: Reads(), approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var changing = await Kit.PublishInvoiceWorkflowAsync(procedureConfig: Changes(), approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });

        foreach (var key in new[] { reading, changing })
        {
            var id = await Kit.SubmitNewAsync(key, Data());
            await RunEngineAsync(id);
            Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
            using (var approver = fixture.Factory.CreateClientAs("dev.operator"))
            using (var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = "ok" }))
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }

            await RunEngineAsync(id);
            Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        }

        Assert.Equal(2, _query.CallCount); // the reading procedure: once, then again to restore its data on resume
        Assert.Equal(1, _write.CallCount); // the changing procedure: once
    }

    [Fact]
    public async Task A_reading_procedure_that_returns_nothing_on_resume_fails_restore()
    {
        _query.Rows = [FakeDatabaseQuery.Row(("balance", 10))];
        var key = await Kit.PublishInvoiceWorkflowAsync(procedureConfig: Reads(), approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var id = await Kit.SubmitNewAsync(key, Data());
        await RunEngineAsync(id);
        using (var approver = fixture.Factory.CreateClientAs("dev.operator"))
        using (var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = "ok" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        _query.Rows = [];
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("procedure.restore", done.GetProperty("failureCode").GetString());
    }
}
