using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;

namespace Verso.Api.Tests;

/// <summary>
/// Generate JSON in real runs (ADR 0074): the invoice's lines become repeated items of a JSON file that is stored as the run's document, saved by Folder
/// output (a fake folder writer) and archived, optionally checked against a JSON Schema first; or the data at a path written as it is. Faults in the data
/// or a file the schema refuses take 'failed'.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class GenerateJsonExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Template = """
        {
          "number": "{{invoice.number}}",
          "customer": "{{customer.name}}",
          "lines": [
            { "v:each": "lines", "v:as": "l", "v:item": { "n": {{verso.position}}, "text": "{{l.description}}", "amount": {{l.amount}} } }
          ],
          "po": { "v:if": "invoice.poNumber", "v:value": "{{invoice.poNumber}}" },
          "totals": {{totals}}
        }
        """;

    private const string Schema = """
        { "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object", "required": ["number", "lines"], "additionalProperties": false,
          "properties": {
            "number": { "type": "string", "pattern": "^INV-" },
            "customer": { "type": "string" },
            "lines": { "type": "array", "minItems": 1, "items": { "$ref": "#/$defs/line" } },
            "po": { "type": "string" },
            "totals": { "type": "object" } },
          "$defs": { "line": { "type": "object", "required": ["n", "text", "amount"],
            "properties": { "n": { "type": "integer", "minimum": 1 }, "text": { "type": "string", "maxLength": MAX }, "amount": { "type": "number", "multipleOf": 0.01 } } } } }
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

    private static JsonObject Generate(string json = Template, string schema = "", string fileName = "{{invoice.number}}", string mode = "template", string dataPath = "") =>
        Node("json", "generate-json", "Generate JSON", new JsonObject
        {
            ["mode"] = mode, ["json"] = json, ["dataPath"] = dataPath, ["fileName"] = fileName, ["indent"] = true, ["schema"] = schema,
        });

    private static JsonObject Save() =>
        Node("folder", "folder-output", "Folder output", new JsonObject { ["location"] = "exports", ["folder"] = "", ["fileName"] = "", ["ifExists"] = "fail" });

    private static JsonObject Archive() => Node("archive", "archive", "Archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() });

    private static JsonObject Chain(params JsonObject[] steps)
    {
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

    private static JsonObject Flow(JsonObject generate) => Chain(Trigger(), generate, Save(), Archive());

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject definition, JsonNode? data = null)
    {
        var key = await Kit.PublishDefinitionAsync(definition);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task Makes_a_json_document_that_folder_output_saves_and_archive_keeps()
    {
        var (_, done) = await RunAsync(Flow(Generate()));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901.json", write.FileName);
        using var file = JsonDocument.Parse(write.Content);
        var root = file.RootElement;
        Assert.Equal("INV-2026-003901", root.GetProperty("number").GetString());
        Assert.Equal([1, 2, 3], root.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("n").GetInt32()));
        Assert.Equal(["4031.33", "592.04", "12.5"], root.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("amount").GetRawText()));
        Assert.Equal("PO-55120", root.GetProperty("po").GetString());
        Assert.Equal(5516.69m, root.GetProperty("totals").GetProperty("gross").GetDecimal());
        Assert.DoesNotContain("v:", Encoding.UTF8.GetString(write.Content), StringComparison.Ordinal);

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "json");
        Assert.Equal(Verso.Domain.Documents.Document.JsonContentType, document.GetProperty("contentType").GetString());
        Assert.Equal("INV-2026-003901.json", document.GetProperty("fileName").GetString());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), document.GetProperty("sha256").GetString());
        Assert.Equal("Archived", document.GetProperty("status").GetString());

        var result = Step(done, "json").GetProperty("result");
        Assert.Equal(3, result.GetProperty("items").GetInt32());
        Assert.Equal("template", result.GetProperty("mode").GetString());
        Assert.False(result.GetProperty("schemaChecked").GetBoolean());
        Assert.DoesNotContain("Reactive", result.GetRawText(), StringComparison.Ordinal); // counts and names only, never a value
    }

    [Fact]
    public async Task The_data_mode_writes_the_data_at_a_path_as_it_is()
    {
        var (_, done) = await RunAsync(Flow(Generate(mode: "data", dataPath: "customer", json: "", fileName: "customer")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("customer.json", write.FileName);
        using var file = JsonDocument.Parse(write.Content);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(ExecutionTestKit.Sample["customer"]), file.RootElement));
    }

    [Fact]
    public async Task A_file_that_matches_its_schema_is_stored()
    {
        var (_, done) = await RunAsync(Flow(Generate(schema: Schema.Replace("MAX", "100", StringComparison.Ordinal))));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.True(Step(done, "json").GetProperty("result").GetProperty("schemaChecked").GetBoolean());
        Assert.Single(_folder.Writes);
    }

    [Fact]
    public async Task A_file_the_schema_refuses_rejects_the_run_without_echoing_a_value()
    {
        var (_, done) = await RunAsync(Flow(Generate(schema: Schema.Replace("MAX", "30", StringComparison.Ordinal))));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("document.data_incomplete", done.GetProperty("failureCode").GetString());
        var step = Step(done, "json");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        var issue = Assert.Single(step.GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("json.schema_invalid", issue.GetProperty("code").GetString());
        Assert.Equal("$.lines[0].text", issue.GetProperty("path").GetString()); // only the first line's text is over 30 characters
        Assert.Equal("#/$defs/line/properties/text/maxLength", issue.GetProperty("schemaPath").GetString());
        Assert.DoesNotContain("Electricity", done.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(_folder.Writes);
        Assert.Empty(done.GetProperty("documents").EnumerateArray());
    }

    [Fact]
    public async Task A_value_the_data_does_not_have_rejects_the_run()
    {
        var data = ExecutionTestKit.Sample;
        data["customer"]!.AsObject().Remove("name");

        var (_, done) = await RunAsync(Flow(Generate()), data);

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        var issue = Assert.Single(Step(done, "json").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("json.value_missing", issue.GetProperty("code").GetString());
        Assert.Equal("customer.name", issue.GetProperty("field").GetString());
        Assert.Empty(_folder.Writes);
    }

    [Fact]
    public async Task Runs_again_without_making_a_second_document()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "json");
    }

    [Fact]
    public async Task Publishing_records_the_template_and_only_the_schemas_hash()
    {
        var schema = Schema.Replace("MAX", "100", StringComparison.Ordinal);
        var key = await Kit.PublishDefinitionAsync(Flow(Generate(schema: schema)));

        var details = await Kit.WithDbAsync(db => db.AuditEntries
            .Where(a => a.Action == "WorkflowPublished" && db.Workflows.Any(w => w.Key == key && a.EntityId == w.Id.ToString()))
            .Select(a => a.Details).SingleAsync());

        using var audit = JsonDocument.Parse(details!);
        var entry = Assert.Single(audit.RootElement.GetProperty("jsonDocuments").EnumerateArray());
        Assert.Equal("template", entry.GetProperty("mode").GetString());
        Assert.Equal(Template, entry.GetProperty("template").GetString());
        Assert.Equal(schema.Trim().Length, entry.GetProperty("schemaLength").GetInt32());
        Assert.Equal(64, entry.GetProperty("schemaSha256").GetString()!.Length);
        Assert.DoesNotContain("multipleOf", details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_or_schema_that_cannot_be_used_is_refused_before_anything_runs()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

        foreach (var (broken, code) in new[]
        {
            (Generate(json: """{ "a": [ { "v:each": "lines", "v:as": "verso", "v:item": 1 } ] }"""), "json.each_invalid"),
            (Generate(schema: """{ "$ref": "https://example.test/s.json" }"""), "json.schema_reference_not_allowed"),
        })
        {
            using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["definition"] = Flow(broken), ["data"] = ExecutionTestKit.Sample.DeepClone() });

            Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
            Assert.Contains(code, await start.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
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
        Assert.Equal(3, Step(done, "json").GetProperty("result").GetProperty("items").GetInt32());
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "json");
        Assert.Empty(_folder.Writes); // Folder output is simulated in a test run
    }
}
