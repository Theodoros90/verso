using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;

namespace Verso.Api.Tests;

/// <summary>
/// Generate CSV in real runs (ADR 0075): the invoice's lines become the rows of a CSV file that is stored as the run's document, saved by Folder output (a
/// fake folder writer) and archived. A value that doesn't fit its column takes 'failed'.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class GenerateCsvExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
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

    private static JsonObject Generate(string columns = Columns, string separator = ";", string @decimal = ",", string encoding = "utf-8-bom") =>
        Node("csv", "generate-csv", "Generate CSV", new JsonObject
        {
            ["list"] = "lines", ["columns"] = columns, ["header"] = true, ["separator"] = separator, ["decimal"] = @decimal, ["dateFormat"] = "yyyy-mm-dd",
            ["quote"] = "needed", ["lineEnd"] = "crlf", ["encoding"] = encoding, ["formulas"] = "neutralise", ["fileName"] = "{{invoice.number}}-lines",
        });

    private static JsonObject Save() =>
        Node("folder", "folder-output", "Folder output", new JsonObject { ["location"] = "exports", ["folder"] = "", ["fileName"] = "", ["ifExists"] = "fail" });

    private static JsonObject Archive() => Node("archive", "archive", "Archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() });

    private static JsonObject Flow(JsonObject generate)
    {
        JsonObject[] steps = [Trigger(), generate, Save(), Archive()];
        string[] ports = ["out", "success", "saved"];
        var nodes = new JsonArray();
        var edges = new JsonArray();
        for (var i = 0; i < steps.Length; i++)
        {
            nodes.Add(steps[i]);
            if (i > 0)
            {
                edges.Add(new JsonObject
                {
                    ["id"] = $"e{i}", ["source"] = (string)steps[i - 1]["id"]!, ["sourcePort"] = ports[i - 1], ["target"] = (string)steps[i]["id"]!, ["targetPort"] = "in",
                });
            }
        }

        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private async Task<JsonElement> RunAsync(JsonObject definition, JsonNode? data = null)
    {
        var key = await Kit.PublishDefinitionAsync(definition);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task Makes_a_csv_document_that_folder_output_saves_and_archive_keeps()
    {
        var done = await RunAsync(Flow(Generate()));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901-lines.csv", write.FileName);
        Assert.Equal([0xEF, 0xBB, 0xBF], write.Content[..3]);
        Assert.Equal(
            "Description;Quantity;Amount\r\n"
            + "Electricity supply, October 2026 (commercial tariff);18450;4031,33\r\n"
            + "Reactive power surcharge;1;592,04\r\n"
            + "Meter rental;1;12,5\r\n",
            Encoding.UTF8.GetString(write.Content[3..]));

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "csv");
        Assert.Equal(Verso.Domain.Documents.Document.CsvContentType, document.GetProperty("contentType").GetString());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), document.GetProperty("sha256").GetString());
        Assert.Equal("Archived", document.GetProperty("status").GetString());

        var result = Step(done, "csv").GetProperty("result");
        Assert.Equal(3, result.GetProperty("rows").GetInt32());
        Assert.Equal(3, result.GetProperty("columns").GetInt32());
        Assert.Equal("utf-8-bom", result.GetProperty("encoding").GetString());
        Assert.DoesNotContain("Reactive", result.GetRawText(), StringComparison.Ordinal); // counts and names only, never a value
    }

    [Fact]
    public async Task A_value_that_does_not_fit_its_column_rejects_the_run_without_echoing_it()
    {
        var done = await RunAsync(Flow(Generate(columns: "Description = description | date")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("document.data_incomplete", done.GetProperty("failureCode").GetString());
        var step = Step(done, "csv");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        var issues = step.GetProperty("result").GetProperty("issues").EnumerateArray().ToList();
        Assert.Equal(3, issues.Count);
        Assert.All(issues, i => Assert.Equal("csv.value_invalid", i.GetProperty("code").GetString()));
        Assert.DoesNotContain("Electricity", done.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(_folder.Writes);
        Assert.Empty(done.GetProperty("documents").EnumerateArray());
    }

    [Fact]
    public async Task Runs_again_without_making_a_second_document()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "csv");
    }

    [Fact]
    public async Task Publishing_records_the_columns_and_the_form_of_the_file()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));

        var details = await Kit.WithDbAsync(db => db.AuditEntries
            .Where(a => a.Action == "WorkflowPublished" && db.Workflows.Any(w => w.Key == key && a.EntityId == w.Id.ToString()))
            .Select(a => a.Details).SingleAsync());

        using var audit = JsonDocument.Parse(details!);
        var entry = Assert.Single(audit.RootElement.GetProperty("csvFiles").EnumerateArray());
        Assert.Equal("lines", entry.GetProperty("list").GetString());
        Assert.Equal(Columns, entry.GetProperty("columns").GetString());
        Assert.Equal(";", entry.GetProperty("separator").GetString());
        Assert.Equal(",", entry.GetProperty("decimal").GetString());
        Assert.Equal("neutralise", entry.GetProperty("formulas").GetString());
    }

    [Fact]
    public async Task Settings_that_cannot_be_used_are_refused_before_anything_runs()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject
        {
            ["definition"] = Flow(Generate(separator: ",", @decimal: ",")), ["data"] = ExecutionTestKit.Sample.DeepClone(),
        });

        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        var body = await start.Content.ReadAsStringAsync();
        Assert.Contains("config.invalid", body, StringComparison.Ordinal);
        Assert.Contains("decimal", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_test_run_makes_the_document_for_real()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["data"] = ExecutionTestKit.Sample.DeepClone() });
        Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        var test = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("executionId").GetGuid();
        await Kit.RunEngineAsync(test, _printer, _store, _jobs, metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(test);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "csv");
        Assert.Empty(_folder.Writes); // Folder output is simulated in a test run
    }
}
