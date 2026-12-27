using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Printing;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Print document step in a real run (ADR 0084): one job per execution of the step, never repeated once it may have been sent; with 'completed' the run
/// waits and the Worker's follow-up ends it. The printer is a <see cref="FakePrintDocuments"/> when printing and a <see cref="FakePrinterClient"/> behind the
/// follow-up.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class PrintDocumentExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _pdf = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakePrintDocuments _printing = new();
    private readonly FakePrinterClient _printer = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Config(string connection = "office", string waitFor = "accepted", int hours = 24) => new()
    {
        ["connection"] = connection, ["copies"] = 2, ["sides"] = "one-sided", ["paper"] = "a4", ["tray"] = "tray-2", ["color"] = "monochrome", ["waitFor"] = waitFor, ["giveUpAfterHours"] = hours,
    };

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id) => Kit.RunEngineAsync(id, _pdf, _store, _jobs, printing: _printing);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, bool failedToArchive = false)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(printDocumentConfig: config, printFailedToArchive: failedToArchive);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private Task<List<string?>> AuditAsync(Guid id, string action) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == action).Select(a => a.Details).ToListAsync());

    private async Task<string> CreateConnectionAsync(bool allowPrinting = true)
    {
        var key = $"pr-{Guid.NewGuid():N}"[..20];
        using var response = await _client.PostAsJsonAsync("/api/v1/printer-connections", new { key, name = "Printer " + key, host = "printer.example.test", allowPrinting });
        response.EnsureSuccessStatusCode();
        return key;
    }

    private async Task<Guid> WaitingRunAsync(int hours = 24, bool failedToArchive = false)
    {
        var (id, waiting) = await RunAsync(Config(await CreateConnectionAsync(), "completed", hours), failedToArchive);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());
        return id;
    }

    /// <summary>One follow-up pass over this run's job, <paramref name="elapsed"/> after it was sent (its times are moved into the past; the clock stays real).</summary>
    private async Task PollAsync(Guid executionId, TimeSpan elapsed)
    {
        var wait = await Kit.WithDbAsync(db => db.PrintJobWaits.AsNoTracking().SingleAsync(w => w.ExecutionId == executionId && w.ResolvedAt == null));
        await Kit.WithDbAsync(async db =>
        {
            // Jobs other tests left open would be asked as well: only this one is due.
            await db.PrintJobWaits.Where(w => w.Id != wait.Id && w.ResolvedAt == null).ExecuteUpdateAsync(s => s.SetProperty(w => w.NextCheckAt, DateTimeOffset.UtcNow.AddDays(1)));
            return await db.PrintJobWaits.Where(w => w.Id == wait.Id).ExecuteUpdateAsync(s => s
                .SetProperty(w => w.CreatedAt, wait.CreatedAt - elapsed).SetProperty(w => w.DueAt, wait.DueAt - elapsed).SetProperty(w => w.NextCheckAt, DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1)));
        });
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        var service = new PrintDocumentService(db, fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _printer, new PrinterConnectionOptions());
        await new PrintJobPolling(db, service, _jobs, TimeProvider.System, NullLogger<PrintJobPolling>.Instance).PollAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Prints_the_runs_pdf_once_with_the_steps_options_and_goes_on()
    {
        var (id, done) = await RunAsync(Config());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var (connection, plan) = Assert.Single(_printing.Jobs);
        Assert.Equal("office", connection);
        Assert.Equal((2, "one-sided", "a4", "tray-2", "monochrome"), (plan.Copies, plan.Sides, plan.Paper, plan.Tray, plan.Color));
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(plan.Pdf), StringComparison.Ordinal);
        Assert.Equal(PrintDocumentStep.JobName(id, "print", 0), plan.JobName);

        var step = Step(done, "print");
        Assert.Equal("success", step.GetProperty("outputPort").GetString());
        Assert.Equal(41, step.GetProperty("result").GetProperty("printerJobId").GetInt32());
        Assert.False(step.GetProperty("result").GetProperty("optionsChanged").GetBoolean());
        Assert.DoesNotContain("INV-2026-003901", step.GetProperty("result").GetRawText(), StringComparison.Ordinal); // not the document's name
        var audit = Assert.Single(await AuditAsync(id, "PrintJobSent"));
        Assert.DoesNotContain("INV-2026-003901", audit!, StringComparison.Ordinal);
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());
    }

    [Fact]
    public async Task An_unknown_outcome_fails_the_run_at_once_with_the_job_name()
    {
        _printing.Result = PrintResult.Unknown();
        var (id, done) = await RunAsync(Config());

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("print.outcome_unknown", done.GetProperty("failureCode").GetString());
        Assert.Contains(PrintDocumentStep.JobName(id, "print", 0), done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
        Assert.Single(_printing.Jobs);

        _printing.Throw = new InvalidOperationException("surprise with a secret");
        var (_, surprise) = await RunAsync(Config());
        Assert.Equal("print.outcome_unknown", surprise.GetProperty("failureCode").GetString());
        Assert.DoesNotContain("secret", surprise.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(2, _printing.Jobs.Count);
    }

    [Fact]
    public async Task A_refusal_fails_the_run_without_another_try_and_a_busy_printer_is_tried_again()
    {
        _printing.Result = PrintResult.Known("print.option_not_supported");
        var (_, refused) = await RunAsync(Config());
        Assert.Equal(("Failed", "print.option_not_supported"), (refused.GetProperty("status").GetString(), refused.GetProperty("failureCode").GetString()));
        Assert.Single(_printing.Jobs);

        _printing.Jobs.Clear();
        _printing.Result = PrintResult.Known("print.not_accepting", retryable: true);
        var (id, busy) = await RunAsync(Config());
        Assert.Equal("Running", busy.GetProperty("status").GetString()); // a busy printer has no job, so another try is scheduled
        Assert.Single(_jobs.Scheduled);

        _printing.Result = PrintResult.Accepted(42);
        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _printing.Jobs.Count);
        Assert.Equal(_printing.Jobs[0].Plan.JobName, _printing.Jobs[1].Plan.JobName);
    }

    [Fact]
    public async Task A_step_found_running_after_a_crash_is_an_unknown_outcome_and_does_not_print_again()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(printDocumentConfig: Config());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        _printing.Throw = new OperationCanceledException();
        try
        {
            await RunEngineAsync(id);
        }
        catch (OperationCanceledException)
        {
            // as a Worker that stops mid-print
        }

        _printing.Throw = null;
        await Kit.WithDbAsync(db => db.Executions.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.LockedUntil, DateTimeOffset.UtcNow.AddMinutes(-1))));
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal(("Failed", "print.outcome_unknown"), (done.GetProperty("status").GetString(), done.GetProperty("failureCode").GetString()));
        Assert.Single(_printing.Jobs);
    }

    [Fact]
    public async Task Completed_makes_the_run_wait_and_a_finished_job_resumes_it_down_success()
    {
        var id = await WaitingRunAsync();
        await RunEngineAsync(id); // a re-delivered job prints nothing
        Assert.Single(_printing.Jobs);

        await PollAsync(id, TimeSpan.FromMinutes(2));
        Assert.Equal([41], _printer.Asked);
        Assert.Contains(id, _jobs.Enqueued);
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("success", Step(done, "print").GetProperty("outputPort").GetString());
        Assert.Equal("completed", Step(done, "print").GetProperty("result").GetProperty("state").GetString());
        Assert.Single(_printing.Jobs);
        Assert.Single(await AuditAsync(id, "PrintJobEnded"));
        var events = await Kit.GetEventTypesAsync(id);
        Assert.Contains(ExecutionEventTypes.PrintRequested, events);
        Assert.Contains(ExecutionEventTypes.PrintResolved, events);
    }

    [Theory]
    [InlineData(PrinterJobState.Cancelled, "print.job_cancelled")]
    [InlineData(PrinterJobState.Aborted, "print.job_aborted")]
    [InlineData(PrinterJobState.Gone, "print.result_unknown")]
    public async Task A_job_that_ends_badly_fails_the_run_and_an_operator_retry_prints_again(PrinterJobState state, string code)
    {
        var id = await WaitingRunAsync();
        _printer.Status = PrintJobStatus.Of(state);
        await PollAsync(id, TimeSpan.FromMinutes(2));
        await RunEngineAsync(id);

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal(("Failed", code), (failed.GetProperty("status").GetString(), failed.GetProperty("failureCode").GetString()));
        Assert.Equal("Failed", Step(failed, "print").GetProperty("status").GetString());
        Assert.Single(_printing.Jobs);

        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }

        await RunEngineAsync(id);
        Assert.Equal(2, _printing.Jobs.Count);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString()); // waits for the new job
        _printer.Status = PrintJobStatus.Of(PrinterJobState.Completed);
        await PollAsync(id, TimeSpan.FromMinutes(2));
        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_connected_failed_port_handles_a_cancelled_job()
    {
        var id = await WaitingRunAsync(failedToArchive: true);
        _printer.Status = PrintJobStatus.Of(PrinterJobState.Cancelled);
        await PollAsync(id, TimeSpan.FromMinutes(2));
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("failed", Step(done, "print").GetProperty("outputPort").GetString());
        Assert.Equal("print.job_cancelled", Step(done, "print").GetProperty("result").GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_unreachable_printer_is_asked_again_until_the_time_limit()
    {
        var id = await WaitingRunAsync(hours: 2);
        _printer.Status = PrintJobStatus.Failed("print.unreachable");
        await PollAsync(id, TimeSpan.FromMinutes(5));
        var wait = await Kit.WithDbAsync(db => db.PrintJobWaits.AsNoTracking().SingleAsync(w => w.ExecutionId == id));
        Assert.Equal(("print.unreachable", (DateTimeOffset?)null), (wait.LastError, wait.ResolvedAt));

        await PollAsync(id, TimeSpan.FromHours(2));
        await RunEngineAsync(id);
        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("print.not_finished", done.GetProperty("failureCode").GetString());
        Assert.Equal("print.unreachable", Step(done, "print").GetProperty("result").GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task A_stopped_printer_is_shown_on_the_waiting_step_once_and_cleared_when_it_goes_on()
    {
        var id = await WaitingRunAsync();
        _printer.Status = PrintJobStatus.Of(PrinterJobState.NeedsAttention);
        await PollAsync(id, TimeSpan.FromMinutes(1));
        await PollAsync(id, TimeSpan.FromMinutes(1));
        Assert.True(Step(await Kit.GetExecutionAsync(id), "print").GetProperty("result").GetProperty("needsAttention").GetBoolean());
        Assert.Single(await Kit.GetEventTypesAsync(id), ExecutionEventTypes.PrintStateChanged);

        _printer.Status = PrintJobStatus.Of(PrinterJobState.Open);
        await PollAsync(id, TimeSpan.FromMinutes(1));
        Assert.False(Step(await Kit.GetExecutionAsync(id), "print").GetProperty("result").GetProperty("needsAttention").GetBoolean());
    }

    [Fact]
    public async Task Switching_printing_off_stops_new_jobs_but_not_the_answer_of_one_already_sent()
    {
        var id = await WaitingRunAsync();
        await Kit.WithDbAsync(db => db.PrinterConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowPrinting, false)));

        await PollAsync(id, TimeSpan.FromMinutes(1));
        await RunEngineAsync(id);

        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_job_without_a_number_cannot_be_followed()
    {
        _printing.Result = PrintResult.Accepted(null);
        var (id, done) = await RunAsync(Config(waitFor: "completed"));

        Assert.Equal("print.result_unknown", done.GetProperty("failureCode").GetString());
        Assert.False(await Kit.WithDbAsync(db => db.PrintJobWaits.AnyAsync(w => w.ExecutionId == id)));
    }

    [Fact]
    public async Task Publishing_records_the_printer_and_options_in_the_audit()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(printDocumentConfig: Config("audited-printer"));
        Assert.NotEmpty(key);

        var details = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.Details!.Contains("audited-printer")).Select(a => a.Details!).ToListAsync());
        Assert.Contains(details, d => d.Contains("printDocuments", StringComparison.Ordinal) && d.Contains("tray-2", StringComparison.Ordinal));
    }
}
