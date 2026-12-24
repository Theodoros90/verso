using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;

namespace Verso.Api.Tests;

/// <summary>
/// Generate XML in real runs (ADR 0073): the invoice's lines become repeated elements of an XML file that is stored as the run's document, saved by Folder
/// output (a fake folder writer) and archived, optionally checked against an XSD first. Faults in the data or a file the schema refuses take 'failed'.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class GenerateXmlExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Template = """
        <?xml version="1.0" encoding="UTF-8"?>
        <Invoice xmlns="urn:test:invoice" xmlns:v="urn:verso:xml-template" number="{{invoice.number}}">
          <Customer>{{customer.name}}</Customer>
          <Line v:each="lines" v:as="l" n="{{verso.position}}">
            <Text>{{l.description}}</Text>
            <Amount>{{l.amount}}</Amount>
          </Line>
          <Po v:if="invoice.poNumber">{{invoice.poNumber}}</Po>
        </Invoice>
        """;

    private const string Schema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:test:invoice" xmlns="urn:test:invoice" elementFormDefault="qualified">
          <xs:element name="Invoice">
            <xs:complexType>
              <xs:sequence>
                <xs:element name="Customer" type="xs:string"/>
                <xs:element name="Line" maxOccurs="unbounded">
                  <xs:complexType>
                    <xs:sequence>
                      <xs:element name="Text"><xs:simpleType><xs:restriction base="xs:string"><xs:maxLength value="MAX"/></xs:restriction></xs:simpleType></xs:element>
                      <xs:element name="Amount" type="xs:decimal"/>
                    </xs:sequence>
                    <xs:attribute name="n" type="xs:positiveInteger" use="required"/>
                  </xs:complexType>
                </xs:element>
                <xs:element name="Po" type="xs:string" minOccurs="0"/>
              </xs:sequence>
              <xs:attribute name="number" type="xs:string" use="required"/>
            </xs:complexType>
          </xs:element>
        </xs:schema>
        """;

    private static readonly XNamespace Ns = "urn:test:invoice";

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

    private static JsonObject Generate(string xml = Template, string schema = "", string fileName = "{{invoice.number}}") =>
        Node("xml", "generate-xml", "Generate XML", new JsonObject { ["xml"] = xml, ["fileName"] = fileName, ["indent"] = true, ["schema"] = schema });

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
    public async Task Makes_an_xml_document_that_folder_output_saves_and_archive_keeps()
    {
        var (_, done) = await RunAsync(Flow(Generate()));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901.xml", write.FileName);
        var root = XDocument.Parse(Encoding.UTF8.GetString(write.Content)).Root!;
        Assert.Equal("INV-2026-003901", root.Attribute("number")!.Value);
        Assert.Equal(["1", "2", "3"], root.Elements(Ns + "Line").Select(l => l.Attribute("n")!.Value));
        Assert.Equal(["4031.33", "592.04", "12.5"], root.Elements(Ns + "Line").Select(l => l.Element(Ns + "Amount")!.Value));
        Assert.Equal("PO-55120", root.Element(Ns + "Po")!.Value);
        Assert.DoesNotContain("urn:verso", Encoding.UTF8.GetString(write.Content), StringComparison.Ordinal);

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "xml");
        Assert.Equal(Verso.Domain.Documents.Document.XmlContentType, document.GetProperty("contentType").GetString());
        Assert.Equal("INV-2026-003901.xml", document.GetProperty("fileName").GetString());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), document.GetProperty("sha256").GetString());
        Assert.Equal("Archived", document.GetProperty("status").GetString());

        var result = Step(done, "xml").GetProperty("result");
        Assert.Equal(3, result.GetProperty("elements").GetInt32());
        Assert.False(result.GetProperty("schemaChecked").GetBoolean());
        Assert.DoesNotContain("Reactive", result.GetRawText(), StringComparison.Ordinal); // counts and names only, never a value
    }

    [Fact]
    public async Task A_file_that_matches_its_schema_is_stored()
    {
        var (_, done) = await RunAsync(Flow(Generate(schema: Schema.Replace("MAX", "100", StringComparison.Ordinal))));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.True(Step(done, "xml").GetProperty("result").GetProperty("schemaChecked").GetBoolean());
        Assert.Single(_folder.Writes);
    }

    [Fact]
    public async Task A_file_the_schema_refuses_rejects_the_run_without_echoing_a_value()
    {
        var (_, done) = await RunAsync(Flow(Generate(schema: Schema.Replace("MAX", "30", StringComparison.Ordinal))));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("document.data_incomplete", done.GetProperty("failureCode").GetString());
        var step = Step(done, "xml");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        var issue = Assert.Single(step.GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("xml.schema_invalid", issue.GetProperty("code").GetString());
        Assert.Equal("/Invoice/Line/Text", issue.GetProperty("element").GetString()); // only the first line's text is over 30 characters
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
        var issue = Assert.Single(Step(done, "xml").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("xml.value_missing", issue.GetProperty("code").GetString());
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
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "xml");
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
        var entry = Assert.Single(audit.RootElement.GetProperty("xmlDocuments").EnumerateArray());
        Assert.Equal(Template, entry.GetProperty("template").GetString());
        Assert.Equal(schema.Trim().Length, entry.GetProperty("schemaLength").GetInt32());
        Assert.Equal(64, entry.GetProperty("schemaSha256").GetString()!.Length);
        Assert.DoesNotContain("xs:restriction", details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_template_that_cannot_be_used_is_refused_before_anything_runs()
    {
        var key = await Kit.PublishDefinitionAsync(Flow(Generate()));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        var broken = Flow(Generate(xml: "<R xmlns:v=\"urn:verso:xml-template\"><A v:each=\"lines\" v:as=\"verso\"/></R>"));

        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["definition"] = broken, ["data"] = ExecutionTestKit.Sample.DeepClone() });

        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        Assert.Contains("xml.each_invalid", await start.Content.ReadAsStringAsync(), StringComparison.Ordinal);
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
        Assert.Equal(3, Step(done, "xml").GetProperty("result").GetProperty("elements").GetInt32());
        Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "xml");
        Assert.Empty(_folder.Writes); // Folder output is simulated in a test run
    }
}
