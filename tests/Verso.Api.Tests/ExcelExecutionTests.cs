using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Ingestion;

namespace Verso.Api.Tests;

/// <summary>
/// Generate Excel and Add rows to Excel in real runs (ADR 0065): the invoice's lines become the rows of a workbook that is stored as the run's document,
/// saved by Folder output and archived, or added to a workbook in a local location through the folder writer (a fake here; the real folder is covered by
/// LocalMetadataFolderWriterTests). Every workbook is read back with Verso's own reader.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExcelExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Columns = "Description = description\nQuantity = qty | number\nAmount = amount";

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

    private static JsonObject Node(string id, string type, string title, JsonNode config) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = title, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
    };

    private static JsonObject Trigger() => Node("trigger", "api-trigger", "API trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" });

    private static JsonObject Generate(string list = "lines", string columns = Columns, string fileName = "{{invoice.number}}-lines.xlsx", string sheetName = "Lines") =>
        Node("excel", "generate-excel", "Generate Excel", new JsonObject { ["list"] = list, ["columns"] = columns, ["sheetName"] = sheetName, ["fileName"] = fileName });

    private static JsonObject Save(string fileName = "{{invoice.number}}-lines.xlsx") =>
        Node("folder", "folder-output", "Folder output", new JsonObject { ["location"] = "ledgers", ["folder"] = "", ["fileName"] = fileName, ["ifExists"] = "fail" });

    private static JsonObject Add(string fileName = "ledger.xlsx", string ifMissing = "create", string list = "lines", string columns = Columns) =>
        Node("append", "append-excel", "Add rows to Excel", new JsonObject
        {
            ["location"] = "ledgers", ["folder"] = "2026", ["fileName"] = fileName, ["ifMissing"] = ifMissing, ["list"] = list, ["columns"] = columns, ["sheetName"] = "Ledger",
        });

    private static JsonObject Archive() => Node("archive", "archive", "Archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() });

    private static JsonObject Chain(params (JsonObject Node, string Port)[] steps)
    {
        if (steps[^1].Port.Length > 0)
        {
            steps = [.. steps, (Archive(), "")];
        }

        var nodes = new JsonArray();
        var edges = new JsonArray();
        for (var i = 0; i < steps.Length; i++)
        {
            nodes.Add(steps[i].Node);
            if (i > 0)
            {
                edges.Add(new JsonObject
                {
                    ["id"] = $"e{i}", ["source"] = (string)steps[i - 1].Node["id"]!, ["sourcePort"] = steps[i - 1].Port, ["target"] = (string)steps[i].Node["id"]!, ["targetPort"] = "in",
                });
            }
        }

        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject definition, JsonNode? data = null)
    {
        var key = await Kit.PublishDefinitionAsync(definition);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private static string Csv(byte[] workbook)
    {
        var (csv, problem) = ExcelWorkbook.ToCsv(workbook);
        Assert.Null(problem);
        return csv!;
    }

    private Task<List<string?>> AuditAsync(Guid id, string action) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == action).Select(a => a.Details).ToListAsync());

    // Generate Excel ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_makes_a_workbook_that_folder_output_saves_and_archive_keeps()
    {
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Save(), "saved")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901-lines.xlsx", write.FileName);
        Assert.Equal(
            "Description,Quantity,Amount\r\nElectricity supply, October 2026 (commercial tariff),18450,4031.33\r\n".Replace("Electricity supply, October 2026 (commercial tariff)", "\"Electricity supply, October 2026 (commercial tariff)\"", StringComparison.Ordinal)
            + "Reactive power surcharge,1,592.04\r\nMeter rental,1,12.5\r\n",
            Csv(write.Content));

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "excel");
        Assert.Equal(Verso.Domain.Documents.Document.XlsxContentType, document.GetProperty("contentType").GetString());
        Assert.Equal("INV-2026-003901-lines.xlsx", document.GetProperty("fileName").GetString());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), document.GetProperty("sha256").GetString());
        Assert.Equal("Archived", document.GetProperty("status").GetString());

        var result = Step(done, "excel").GetProperty("result");
        Assert.Equal(3, result.GetProperty("rows").GetInt32());
        Assert.Equal(3, result.GetProperty("columns").GetInt32());
        Assert.DoesNotContain("Reactive", result.GetRawText(), StringComparison.Ordinal); // counts and names only, never a cell
        Assert.Single(await AuditAsync(id, "FolderFileSaved"));
    }

    [Fact]
    public async Task Generate_names_the_sheet_and_keeps_it_for_later_steps()
    {
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(sheetName: "My lines"), "success"), (Save(), "saved")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(Assert.Single(_folder.Writes).Content), System.IO.Compression.ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/workbook.xml")!.Open());
        Assert.Contains("name=\"My lines\"", await reader.ReadToEndAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_with_a_list_the_data_does_not_have_rejects_the_run()
    {
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(list: "payments"), "success"), (Save(), "saved")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("document.data_incomplete", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done, "excel").GetProperty("outputPort").GetString());
        Assert.Equal("excel.list_missing", Step(done, "excel").GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Empty(_folder.Writes);
        Assert.Empty(done.GetProperty("documents").EnumerateArray());
    }

    [Fact]
    public async Task Generate_with_a_value_that_does_not_fit_its_column_rejects_without_echoing_it()
    {
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(columns: "Description = description | number"), "success"), (Save(), "saved")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        var issues = Step(done, "excel").GetProperty("result").GetProperty("issues");
        Assert.Equal("excel.value_invalid", issues[0].GetProperty("code").GetString());
        Assert.DoesNotContain("Electricity", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_runs_again_without_making_a_second_document()
    {
        var key = await Kit.PublishDefinitionAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Save(), "saved")));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "excel");
    }

    // Add rows to Excel -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Add_creates_the_workbook_when_it_is_missing_and_says_so()
    {
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal(("ledgers", "2026", "ledger.xlsx"), (write.Location, write.SubFolder, write.FileName));
        Assert.False(write.Overwrite); // a file that appeared meanwhile is never overwritten
        Assert.Null(write.ExpectedSha256);
        Assert.Equal(UploadSftpStep.TempName(id, "append", 0), write.TempName);
        Assert.StartsWith("Description,Quantity,Amount\r\n", Csv(write.Content), StringComparison.Ordinal);

        var result = Step(done, "append").GetProperty("result");
        Assert.Equal(["key", "folder", "fileName", "rowsAdded", "created", "changed", "sizeBytes", "sha256", "durationMs"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal(3, result.GetProperty("rowsAdded").GetInt32());
        Assert.True(result.GetProperty("created").GetBoolean());

        var audit = Assert.Single(await AuditAsync(id, "ExcelRowsAdded"));
        using var details = JsonDocument.Parse(audit!);
        Assert.Equal(["executionId", "nodeId", "iteration", "key", "folder", "fileName", "rowsAdded", "created", "sizeBytes", "sha256"], details.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("Reactive", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_puts_the_rows_below_an_existing_workbook_and_replaces_only_the_file_it_read()
    {
        var existing = ExcelWorkbookWriter.Create("Ledger", ["Description", "Quantity", "Amount"], [[ExcelCell.FromText("Opening balance"), ExcelCell.FromNumber(1), ExcelCell.FromNumber(100)]]);
        _folder.Seed("ledgers", "2026", "ledger.xlsx", existing);

        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.True(write.Overwrite);
        Assert.Equal(DocumentKeys.Sha256Hex(existing), write.ExpectedSha256);
        var csv = Csv(write.Content);
        Assert.StartsWith("Description,Quantity,Amount\r\nOpening balance,1,100\r\n", csv, StringComparison.Ordinal);
        Assert.EndsWith("Reactive power surcharge,1,592.04\r\nMeter rental,1,12.5\r\n", csv, StringComparison.Ordinal);
        var result = Step(done, "append").GetProperty("result");
        Assert.False(result.GetProperty("created").GetBoolean());
        Assert.Equal(3, result.GetProperty("rowsAdded").GetInt32());
        Assert.Single(await AuditAsync(id, "ExcelRowsAdded"));
    }

    [Fact]
    public async Task Add_with_an_empty_list_leaves_an_existing_file_untouched()
    {
        _folder.Seed("ledgers", "2026", "ledger.xlsx", ExcelWorkbookWriter.Create("Ledger", ["Description"], []));
        var data = ExecutionTestKit.Sample.DeepClone();
        data["lines"] = new JsonArray();

        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")), data);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Empty(_folder.Writes);
        Assert.False(Step(done, "append").GetProperty("result").GetProperty("changed").GetBoolean());
        Assert.Empty(await AuditAsync(id, "ExcelRowsAdded"));
    }

    [Fact]
    public async Task Add_fails_the_run_when_the_file_is_missing_and_the_step_says_fail()
    {
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(ifMissing: "fail"), "saved")));

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("excel.file_missing", done.GetProperty("failureCode").GetString());
        Assert.Empty(_folder.Writes);
        Assert.Empty(_jobs.Scheduled);
        Assert.Empty(await AuditAsync(id, "ExcelRowsAdded"));
    }

    [Fact]
    public async Task Add_with_a_file_that_is_not_a_workbook_fails_the_run_and_changes_nothing()
    {
        _folder.Seed("ledgers", "2026", "ledger.xlsx", "this is not a workbook"u8.ToArray());

        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("workbook.unreadable", done.GetProperty("failureCode").GetString());
        Assert.Empty(_folder.Writes);
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain("this is not", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_with_a_file_name_the_data_cannot_make_rejects_without_reading_or_writing()
    {
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(fileName: "{{invoice.missing}}.xlsx"), "saved")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.excel_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("excel.value_missing", Step(done, "append").GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Empty(_folder.Writes);
    }

    [Fact]
    public async Task Add_with_a_list_the_data_does_not_have_rejects_the_run()
    {
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(list: "payments"), "saved")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.excel_invalid", done.GetProperty("failureCode").GetString());
        Assert.Empty(_folder.Writes);
    }

    [Fact]
    public async Task Add_retries_trouble_before_the_rename_and_then_succeeds()
    {
        _folder.Failure = new MetadataFileException("file.in_use", "x", retryable: true);
        _folder.FailTimes = 1;
        var key = await Kit.PublishDefinitionAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        Assert.Equal("Running", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Single(_jobs.Scheduled);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Single(await AuditAsync(id, "ExcelRowsAdded"));
    }

    [Fact]
    public async Task Add_an_unknown_outcome_fails_without_retry_and_never_repeats()
    {
        _folder.Failure = new MetadataFileException("metadata.outcome_unknown", "x", retryable: false, outcomeUnknown: true);

        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("excel.outcome_unknown", done.GetProperty("failureCode").GetString());
        Assert.Equal(ExcelMessages.OutcomeUnknown, Step(done, "append").GetProperty("error").GetString());
        Assert.Empty(_jobs.Scheduled);
        Assert.Single(_folder.Writes);
        Assert.Empty(await AuditAsync(id, "ExcelRowsAdded"));
    }

    [Fact]
    public async Task Add_a_file_found_running_is_not_run_again_until_an_operator_retries()
    {
        var key = await Kit.PublishDefinitionAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        using (var shutdown = new CancellationTokenSource())
        {
            _folder.During = (_, _) => shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder, ct: shutdown.Token));
            _folder.During = null;
        }

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder); // the redelivered job does not add again

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("excel.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Single(_folder.Writes);
    }

    [Fact]
    public async Task A_test_run_does_not_touch_the_workbook()
    {
        var key = await Kit.PublishDefinitionAsync(Chain((Trigger(), "out"), (Generate(), "success"), (Add(), "saved")));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["data"] = ExecutionTestKit.Sample.DeepClone() });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, start.StatusCode);
        var test = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
        await Kit.RunEngineAsync(test, _printer, _store, _jobs, metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(test);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Empty(_folder.Writes);
        Assert.True(Step(done, "append").GetProperty("result").GetProperty("simulated").GetBoolean());
    }

    [Fact]
    public void An_unknown_outcome_while_updating_is_described_without_the_file_systems_words()
    {
        using var config = JsonDocument.Parse("""{ "location": "ledgers" }""");

        Assert.Equal(("excel.outcome_unknown", ExcelMessages.OutcomeUnknown, false),
            ExecutionEngine.Describe(new InvalidOperationException("share said \\\\secret\\path"), "append-excel", CancellationToken.None, config.RootElement));
    }
}
