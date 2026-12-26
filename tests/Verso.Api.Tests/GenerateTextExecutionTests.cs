using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;

namespace Verso.Api.Tests;

/// <summary>
/// Generate text in real runs (ADR 0076): the invoice becomes a fixed-width text file (header, one record per line, trailer) that is stored as the run's
/// document, saved by Folder output (a fake folder writer) and archived. A value that doesn't fit its width takes 'failed'.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class GenerateTextExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Template = """
        H{{invoice.number | left:16}}{{invoice.date | date:yyyymmdd}}
        {{#each lines as l}}
        D{{verso.position | zeros:3}}{{l.description | left:20}}{{l.amount | implied:2 | zeros:10}}
        {{/each}}
        T{{lines | count | zeros:3}}{{lines | sum:amount | implied:2 | zeros:12}}
        """;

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

    private static JsonObject Generate(string overflow = "cut", string lineEnd = "crlf", string recordLength = "") =>
        Node("text", "generate-text", "Generate text", new JsonObject
        {
            ["text"] = Template, ["lineEnd"] = lineEnd, ["recordLength"] = recordLength, ["encoding"] = "iso-8859-1", ["overflow"] = overflow,
            ["fileName"] = "{{invoice.number}}.dat",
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
    public async Task Makes_a_fixed_width_document_that_folder_output_saves_and_archive_keeps()
    {
        var done = await RunAsync(Flow(Generate()));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901.dat", write.FileName);
        Assert.Equal(
            "HINV-2026-003901 20261102\r\n"
            + "D001Electricity supply, 0000403133\r\n"
            + "D002Reactive power surch0000059204\r\n"
            + "D003Meter rental        0000001250\r\n"
            + "T003000000463587\r\n",
            Encoding.Latin1.GetString(write.Content));

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "text");
        Assert.Equal(Verso.Domain.Documents.Document.TextContentType, document.GetProperty("contentType").GetString());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), document.GetProperty("sha256").GetString());
        Assert.Equal("Archived", document.GetProperty("status").GetString());

        var result = Step(done, "text").GetProperty("result");
        Assert.Equal(5, result.GetProperty("lines").GetInt32());
        Assert.Equal(3, result.GetProperty("items").GetInt32());
        Assert.Equal("iso-8859-1", result.GetProperty("encoding").GetString());
        Assert.DoesNotContain("Reactive", result.GetRawText(), StringComparison.Ordinal); // counts and names only, never a value
    }

    [Fact]
    public async Task A_value_longer_than_its_width_rejects_the_run_without_echoing_it()
    {
        var done = await RunAsync(Flow(Generate(overflow: "refuse")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("document.data_incomplete", done.GetProperty("failureCode").GetString());
        var step = Step(done, "text");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        var issues = step.GetProperty("result").GetProperty("issues").EnumerateArray().ToList();
        Assert.Equal(2, issues.Count);
        Assert.All(issues, i => Assert.Equal("text.value_too_long", i.GetProperty("code").GetString()));
        Assert.Equal([1, 2], issues.Select(i => i.GetProperty("items")[0].GetInt32()));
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
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "text");
    }

    [Fact]
    public async Task Publishing_records_the_template_and_the_form_of_the_file()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));

        var details = await Kit.WithDbAsync(db => db.AuditEntries
            .Where(a => a.Action == "WorkflowPublished" && db.Workflows.Any(w => w.Key == key && a.EntityId == w.Id.ToString()))
            .Select(a => a.Details).SingleAsync());

        using var audit = JsonDocument.Parse(details!);
        var entry = Assert.Single(audit.RootElement.GetProperty("textFiles").EnumerateArray());
        Assert.Equal(Template, entry.GetProperty("template").GetString());
        Assert.Equal("crlf", entry.GetProperty("lineEnd").GetString());
        Assert.Equal("iso-8859-1", entry.GetProperty("encoding").GetString());
        Assert.Equal("{{invoice.number}}.dat", entry.GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task Settings_that_cannot_be_used_are_refused_before_anything_runs()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject
        {
            ["definition"] = Flow(Generate(lineEnd: "none")), ["data"] = ExecutionTestKit.Sample.DeepClone(),
        });

        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        var body = await start.Content.ReadAsStringAsync();
        Assert.Contains("config.invalid", body, StringComparison.Ordinal);
        Assert.Contains("recordLength", body, StringComparison.Ordinal);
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
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "text");
        Assert.Empty(_folder.Writes); // Folder output is simulated in a test run
    }
}
