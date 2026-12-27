using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Ftps;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Upload to FTPS step in a real run (ADR 0080, engine side): the same rules as Upload to SFTP (<see cref="UploadSftpExecutionTests"/>). The server is a
/// <see cref="FakeFtpsUpload"/>; the client's upload is covered by <see cref="FtpsUploadClientTests"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class UploadFtpsExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeFtpsUpload _ftps = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Ftps(string fileName = "INV-{{invoice.number}}.pdf", string ifExists = "fail", string connection = "print-house") => new()
    {
        ["connection"] = connection,
        ["folder"] = "/in/invoices",
        ["fileName"] = fileName,
        ["ifExists"] = ifExists,
    };

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id, CancellationToken ct = default) => Kit.RunEngineAsync(id, _printer, _store, _jobs, ftps: _ftps, ct: ct);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, JsonNode? data = null)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(ftpsConfig: config);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private Task<List<string>> EventTypesAsync(Guid id) =>
        Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == id).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync());

    private Task<List<string?>> UploadAuditAsync(Guid id) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "FtpsFileUploaded").Select(a => a.Details).ToListAsync());

    private async Task AssertFailedWithoutRetryAsync(Guid id, JsonElement done, string code, int calls)
    {
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Equal("Failed", Step(done, "ftps").GetProperty("status").GetString());
        Assert.Equal(calls, _ftps.CallCount);
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));
        Assert.Equal("Pending", Step(done, "archive").GetProperty("status").GetString());
        Assert.Empty(await UploadAuditAsync(id));
    }

    [Fact]
    public async Task Uploads_the_runs_pdf_once_under_the_built_name()
    {
        var (id, done) = await RunAsync(Ftps());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var (connection, plan) = Assert.Single(_ftps.Requests);
        Assert.Equal("print-house", connection);
        Assert.Equal("/in/invoices", plan.Folder);
        Assert.Equal("INV-INV-2026-003901.pdf", plan.FileName);
        Assert.Equal(UploadSftpStep.TempName(id, "ftps", 0), plan.TempName);
        Assert.Matches("^\\.verso-[0-9a-f]{32}\\.part$", plan.TempName);
        Assert.False(plan.Overwrite);
        Assert.StartsWith("%PDF-1.7", Encoding.ASCII.GetString(plan.Content), StringComparison.Ordinal);

        var step = Step(done, "ftps");
        Assert.Equal("success", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(["connection", "folder", "fileName", "sizeBytes", "replaced", "durationMs"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal(plan.Content.Length, result.GetProperty("sizeBytes").GetInt32());
        Assert.False(result.GetProperty("replaced").GetBoolean());
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString()); // the document is still archived after the upload

        var audit = Assert.Single(await UploadAuditAsync(id));
        using var details = JsonDocument.Parse(audit!);
        Assert.Equal(["executionId", "nodeId", "iteration", "connection", "folder", "fileName", "sizeBytes", "replaced"], details.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("INV-INV-2026-003901.pdf", details.RootElement.GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task Empty_file_name_uses_the_documents_name_and_overwrite_is_passed_on()
    {
        _ftps.Replaced = true;

        var (_, done) = await RunAsync(Ftps(fileName: "", ifExists: "overwrite"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var plan = Assert.Single(_ftps.Requests).Plan;
        Assert.Equal("INV-2026-003901.pdf", plan.FileName);
        Assert.True(plan.Overwrite);
        Assert.True(Step(done, "ftps").GetProperty("result").GetProperty("replaced").GetBoolean());
    }

    [Theory]
    [InlineData("{{invoice.missing}}.pdf", "ftps.value_missing", "invoice.missing")]
    [InlineData("{{lines}}.pdf", "ftps.value_invalid", "lines")]
    [InlineData("{{issuer.email}}.pdf", "ftps.file_name_invalid", "fileName")] // '@' is not allowed; only the value shows it
    public async Task A_file_name_the_data_cant_make_rejects_without_calling(string fileName, string code, string field)
    {
        var (id, done) = await RunAsync(Ftps(fileName: fileName));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.ftps_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done, "ftps").GetProperty("outputPort").GetString());
        var issue = Assert.Single(Step(done, "ftps").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal(code, issue.GetProperty("code").GetString());
        Assert.Equal(field, issue.GetProperty("field").GetString());
        Assert.Equal(0, _ftps.CallCount);
        Assert.Empty(await UploadAuditAsync(id));
    }

    [Fact]
    public async Task A_file_already_there_rejects_as_data()
    {
        _ftps.Failure = FtpsUploadResult.Known("ftps.file_exists", retryable: false);

        var (_, done) = await RunAsync(Ftps());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.ftps_invalid", done.GetProperty("failureCode").GetString());
        var issue = Assert.Single(Step(done, "ftps").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("ftps.file_exists", issue.GetProperty("code").GetString());
        Assert.Equal(1, _ftps.CallCount);
        Assert.Empty(_jobs.Scheduled);
    }

    [Theory]
    [InlineData("ftps.uploads_not_allowed")]
    [InlineData("ftps.certificate_mismatch")]
    [InlineData("ftps.login_failed")]
    public async Task A_configuration_fault_fails_the_run_without_retry(string code)
    {
        _ftps.Failure = FtpsUploadResult.Known(code, retryable: false);

        var (id, done) = await RunAsync(Ftps());

        await AssertFailedWithoutRetryAsync(id, done, code, calls: 1);
        Assert.Contains(FtpsMessages.For(code), done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Network_trouble_before_the_rename_is_retried_and_then_succeeds()
    {
        _ftps.Failure = FtpsUploadResult.Known("ftps.unreachable", retryable: true);
        _ftps.FailTimes = 1;

        var (id, paused) = await RunAsync(Ftps());

        Assert.Equal("Running", paused.GetProperty("status").GetString());
        Assert.Single(_jobs.Scheduled);
        Assert.Contains(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(2, _ftps.CallCount);
        Assert.Equal(_ftps.Requests[0].Plan.TempName, _ftps.Requests[1].Plan.TempName); // the retry overwrites its own temporary file
        Assert.Single(await UploadAuditAsync(id));
    }

    [Fact]
    public async Task An_unknown_outcome_fails_without_retry()
    {
        _ftps.Failure = FtpsUploadResult.Unknown();

        var (id, done) = await RunAsync(Ftps());

        await AssertFailedWithoutRetryAsync(id, done, "ftps.outcome_unknown", calls: 1);
        Assert.Equal(FtpsMessages.OutcomeUnknown, Step(done, "ftps").GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_unexpected_exception_fails_unknown_without_retry_and_without_its_text()
    {
        _ftps.Throw = new InvalidOperationException("server said /secret/path");

        var (id, done) = await RunAsync(Ftps());

        await AssertFailedWithoutRetryAsync(id, done, "ftps.outcome_unknown", calls: 1);
        Assert.DoesNotContain("/secret/path", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_upload_found_running_is_not_run_again()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(ftpsConfig: Ftps());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        // First run: stop the Worker during the upload. The step stays Running (the rename may have been sent).
        using (var shutdown = new CancellationTokenSource())
        {
            _ftps.During = () => shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunEngineAsync(id, shutdown.Token));
            _ftps.During = null;
        }

        var stopped = await Kit.GetExecutionAsync(id);
        Assert.Equal("Running", Step(stopped, "ftps").GetProperty("status").GetString());
        Assert.Equal(1, _ftps.CallCount);

        await RunEngineAsync(id); // the redelivered job does not upload again

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("ftps.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Equal(
            "Step 'Upload to FTPS' was started but never recorded as finished (the Worker stopped or crashed): the file may or may not be in the FTPS folder. Check the folder before retrying.",
            failed.GetProperty("failureMessage").GetString());
        Assert.Equal(1, _ftps.CallCount);
        Assert.Empty(_jobs.Scheduled);

        // An operator retry is a person's decision: it uploads once more.
        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }

        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _ftps.CallCount);
    }

    [Fact]
    public async Task A_succeeded_upload_is_not_repeated_when_a_later_step_is_retried()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(ftpsConfig: Ftps());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        _ftps.During = () => _store.FailWrites = true; // the Archive step after the upload hits a storage outage (retryable)
        await RunEngineAsync(id);
        _ftps.During = null;
        _store.FailWrites = false;
        Assert.Single(_jobs.Scheduled);

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, _ftps.CallCount);
        Assert.Single(await UploadAuditAsync(id));
    }

    [Fact]
    public void Run_time_limit_or_a_surprise_during_an_upload_is_a_non_retryable_unknown_failure()
    {
        using var config = JsonDocument.Parse("""{ "connection": "print-house", "folder": "/in" }""");
        using var limit = new CancellationTokenSource();
        limit.Cancel();

        var (code, message, retryable) = ExecutionEngine.Describe(new OperationCanceledException(), "upload-ftps", limit.Token, config.RootElement);
        Assert.Equal("execution.timeout", code);
        Assert.False(retryable);
        Assert.Equal($"The run exceeded its time limit of 5 minutes while the file was being uploaded. {FtpsMessages.OutcomeUnknown}", message);
        Assert.Equal(("ftps.outcome_unknown", FtpsMessages.OutcomeUnknown, false),
            ExecutionEngine.Describe(new InvalidOperationException("x"), "upload-ftps", CancellationToken.None, config.RootElement));
    }

    [Fact]
    public async Task Publishing_records_the_upload_in_the_audit_without_values()
    {
        var connection = $"ftps-{Guid.NewGuid():N}"[..20];
        _ = await Kit.PublishInvoiceWorkflowAsync(ftpsConfig: Ftps(ifExists: "overwrite", connection: connection));

        var published = Assert.Single(await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.Details!.Contains(connection)).Select(a => a.Details!).ToListAsync()));
        using var details = JsonDocument.Parse(published);
        var upload = Assert.Single(details.RootElement.GetProperty("ftpsUploads").EnumerateArray());
        Assert.Equal(["nodeId", "connection", "folder", "fileName", "ifExists"], upload.EnumerateObject().Select(p => p.Name));
        Assert.Equal("INV-{{invoice.number}}.pdf", upload.GetProperty("fileName").GetString());
        Assert.Equal("overwrite", upload.GetProperty("ifExists").GetString());
    }
}
