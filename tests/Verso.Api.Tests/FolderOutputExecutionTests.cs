using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Folder output step in a real run (ADR 0059, engine side): the run's PDF is read back from the store (SHA-256 checked) and goes once to the local
/// folder writer under a temporary name derived from the run; a file name the data can't make, or a file already there, rejects the run; trouble before
/// the rename is retried; anything after it (or a crash mid-write) is an unknown outcome, never retried; a saved file is never repeated on resume.
/// The folder is a fake; the real folder is covered by LocalMetadataFolderWriterTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class FolderOutputExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeMetadataFolderWriter _folder = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Config(string fileName = "{{invoice.number}}.pdf", string ifExists = "fail", string folder = "/invoices/2026/") => new()
    {
        ["location"] = "customer-letters", ["folder"] = folder, ["fileName"] = fileName, ["ifExists"] = ifExists,
    };

    private static JsonElement Step(JsonElement execution, string nodeId = "folder") =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id, CancellationToken ct = default) => Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder, ct: ct);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, JsonNode? data = null)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(folderConfig: config);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private Task<List<string>> EventTypesAsync(Guid id) =>
        Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == id).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync());

    private Task<List<string?>> SaveAuditAsync(Guid id) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "FolderFileSaved").Select(a => a.Details).ToListAsync());

    private async Task AssertFailedWithoutRetryAsync(Guid id, JsonElement done, string code)
    {
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Equal("Failed", Step(done).GetProperty("status").GetString());
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));
        Assert.Equal("Pending", Step(done, "archive").GetProperty("status").GetString());
        Assert.Empty(await SaveAuditAsync(id));
    }

    [Fact]
    public async Task Saves_a_zip_of_the_runs_pdfs_when_a_pack_comes_first()
    {
        _folder.Replaced = false;
        var pack = new JsonObject { ["mode"] = "real", ["name"] = "Pack", ["received"] = false, ["format"] = "zip", ["filename"] = "{{invoice.number}}-pack.zip" };
        var key = await Kit.PublishInvoiceWorkflowAsync(packConfig: pack, folderConfig: Config(fileName: "{{invoice.number}}-pack.zip"));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, combiner: new FakePdfCombiner(), metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901-pack.zip", write.FileName);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(write.Content), System.IO.Compression.ZipArchiveMode.Read);
        Assert.Equal(["INV-2026-003901.pdf", "INV-2026-003901-copy.pdf"], archive.Entries.Select(e => e.FullName).ToList());
    }

    [Fact]
    public async Task Saves_the_pdf_once_under_the_file_name_built_from_the_data()
    {
        _folder.Replaced = false;

        var (id, done) = await RunAsync(Config());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("customer-letters", write.Location);
        Assert.Equal("invoices/2026", write.SubFolder); // the slashes around it are trimmed
        Assert.Equal("INV-2026-003901.pdf", write.FileName);
        Assert.Equal(UploadSftpStep.TempName(id, "folder", 0), write.TempName);
        Assert.False(write.Overwrite);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(write.Content, 0, 4), StringComparison.Ordinal);
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());

        var step = Step(done);
        Assert.Equal("saved", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(["key", "folder", "fileName", "sizeBytes", "sha256", "replaced", "durationMs"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal(write.Content.Length, result.GetProperty("sizeBytes").GetInt32());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), result.GetProperty("sha256").GetString());

        var audit = Assert.Single(await SaveAuditAsync(id));
        using var details = JsonDocument.Parse(audit!);
        Assert.Equal(["executionId", "nodeId", "iteration", "key", "folder", "fileName", "sizeBytes", "sha256", "replaced"], details.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("Kestrel", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_file_name_takes_the_documents_name_and_overwrite_is_passed_on()
    {
        _folder.Replaced = true;

        var (_, done) = await RunAsync(Config(fileName: "", ifExists: "overwrite"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901.pdf", write.FileName);
        Assert.True(write.Overwrite);
        Assert.True(Step(done).GetProperty("result").GetProperty("replaced").GetBoolean());
    }

    [Fact]
    public async Task A_file_name_the_data_cant_make_rejects_without_writing()
    {
        var (id, done) = await RunAsync(Config(fileName: "{{issuer.email}}.pdf")); // "@" is not allowed in a file name

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.folder_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done).GetProperty("outputPort").GetString());
        Assert.Equal("folder.file_name_invalid", Step(done).GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Empty(_folder.Writes);
        Assert.Empty(await SaveAuditAsync(id));
    }

    [Fact]
    public async Task A_missing_value_in_the_file_name_rejects_without_writing()
    {
        var (_, done) = await RunAsync(Config(fileName: "{{invoice.missing}}.pdf"));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        var issue = Assert.Single(Step(done).GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("folder.value_missing", issue.GetProperty("code").GetString());
        Assert.Empty(_folder.Writes);
    }

    [Fact]
    public async Task A_file_already_there_rejects_as_data()
    {
        _folder.Failure = new MetadataFileException("file.exists", "A file with this name is already in the folder.", retryable: false);

        var (id, done) = await RunAsync(Config());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.folder_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("file.exists", Step(done).GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Empty(_jobs.Scheduled);
        Assert.Empty(await SaveAuditAsync(id));
    }

    [Theory]
    [InlineData("file.location_unknown")]
    [InlineData("file.path_not_allowed")]
    [InlineData("file.folder_not_found")]
    [InlineData("file.permission_denied")]
    public async Task A_configuration_fault_fails_the_run_without_retry(string code)
    {
        _folder.Failure = new MetadataFileException(code, "x", retryable: false);

        var (id, done) = await RunAsync(Config());

        await AssertFailedWithoutRetryAsync(id, done, code);
        Assert.Single(_folder.Writes);
    }

    [Fact]
    public async Task Trouble_before_the_rename_is_retried_and_then_succeeds()
    {
        _folder.Failure = new MetadataFileException("file.unavailable", "x", retryable: true);
        _folder.FailTimes = 1;

        var (id, paused) = await RunAsync(Config());

        Assert.Equal("Running", paused.GetProperty("status").GetString());
        Assert.Single(_jobs.Scheduled);

        await RunEngineAsync(id);

        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _folder.Writes.Count);
        Assert.Equal(_folder.Writes[0].TempName, _folder.Writes[1].TempName);
        Assert.Single(await SaveAuditAsync(id));
    }

    [Fact]
    public async Task An_unknown_outcome_fails_without_retry()
    {
        _folder.Failure = new MetadataFileException("metadata.outcome_unknown", "x", retryable: false, outcomeUnknown: true);

        var (id, done) = await RunAsync(Config());

        await AssertFailedWithoutRetryAsync(id, done, "folder.outcome_unknown");
        Assert.Equal(FolderOutputMessages.OutcomeUnknown, Step(done).GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_unexpected_exception_fails_unknown_without_its_text()
    {
        _folder.During = (_, _) => throw new InvalidOperationException("share said \\\\secret\\path");

        var (id, done) = await RunAsync(Config());

        await AssertFailedWithoutRetryAsync(id, done, "folder.outcome_unknown");
        Assert.DoesNotContain("secret", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_save_found_running_is_not_run_again_until_an_operator_retries()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(folderConfig: Config());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        using (var shutdown = new CancellationTokenSource())
        {
            _folder.During = (_, _) => shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunEngineAsync(id, shutdown.Token));
            _folder.During = null;
        }

        Assert.Equal("Running", Step(await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        await RunEngineAsync(id); // the redelivered job does not save again

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("folder.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Single(_folder.Writes);

        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }

        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _folder.Writes.Count);
    }

    [Fact]
    public void Run_time_limit_or_a_surprise_while_saving_is_a_non_retryable_unknown_failure()
    {
        using var config = JsonDocument.Parse("""{ "location": "customer-letters" }""");
        using var limit = new CancellationTokenSource();
        limit.Cancel();

        var (code, message, retryable) = ExecutionEngine.Describe(new OperationCanceledException(), "folder-output", limit.Token, config.RootElement);
        Assert.Equal("execution.timeout", code);
        Assert.False(retryable);
        Assert.Equal($"The run exceeded its time limit of 5 minutes while the file was being saved. {FolderOutputMessages.OutcomeUnknown}", message);
        Assert.Equal(("folder.outcome_unknown", FolderOutputMessages.OutcomeUnknown, false),
            ExecutionEngine.Describe(new InvalidOperationException("x"), "folder-output", CancellationToken.None, config.RootElement));
    }
}
