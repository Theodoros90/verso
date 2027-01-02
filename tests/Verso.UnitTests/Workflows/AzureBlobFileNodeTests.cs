using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.AzureBlob;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Get Azure Blob file step's settings, path and design-time rules (ADR 0098, stage 2).</summary>
public sealed class AzureBlobFileNodeTests
{
    private static JsonObject Config(string field = "maxSize", string value = "10mb")
    {
        var config = new JsonObject
        {
            ["connection"] = "bank-storage", ["container"] = "loan-documents", ["path"] = "Contracts/{{loan.number}} Σύμβαση.pdf",
            ["accept"] = "PDF", ["maxSize"] = "10mb", ["resultName"] = "contract",
        };
        config[field] = value;
        return config;
    }

    private static JsonObject Node(string id, string type, JsonNode c) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = c,
    };

    private static JsonObject Trigger() => Node("trigger", "api-trigger", JsonNode.Parse("""{ "path": "/hooks/x", "auth": "none" }""")!);

    private static JsonObject Edge(string from, string port, string to) =>
        new() { ["id"] = $"{from}-{to}", ["source"] = from, ["sourcePort"] = port, ["target"] = to, ["targetPort"] = "in" };

    private static List<WorkflowIssueDto> Validate(JsonObject definition)
    {
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, _) = WorkflowDefinitionParser.Parse(doc.RootElement);
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues];
    }

    /// <summary>trigger → get (found) → prompt, with the prompt reading <paramref name="file"/>.</summary>
    private static List<WorkflowIssueDto> Issues(JsonObject config, string file = "contract", string port = "found")
    {
        var prompt = new JsonObject
        {
            ["connection"] = "models", ["model"] = "m", ["prompt"] = "Is it signed?", ["source"] = "azure-blob", ["azureBlobFile"] = file,
            ["answer"] = "signed: yes-no required", ["review"] = "not-needed", ["resultName"] = "answer",
        };
        return Validate(new JsonObject
        {
            ["nodes"] = new JsonArray(Trigger(), Node("get", NodeCatalog.GetAzureBlobFile, config), Node("prompt", "ai-prompt", prompt),
                Node("done", "if-else", JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "answer.signed", "op": "is-not-empty", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }""")!)),
            ["edges"] = new JsonArray(Edge("trigger", "out", "get"), Edge("get", port, "prompt"), Edge("prompt", "answered", "done")),
        });
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void A_complete_step_is_valid_and_unconnected_outputs_say_what_happens()
    {
        var issues = Issues(Config());
        Assert.DoesNotContain(issues, i => i.Severity == GraphValidator.Error);
        Assert.Equal(["failed", "not-found"], issues.Where(i => i.NodeId == "get").Select(i => i.Port).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("container", "https://example.com/loans")]
    [InlineData("path", "Contracts/../a.pdf")]
    [InlineData("path", "Contracts//a.pdf")]
    [InlineData("path", "Contracts\\a.pdf")]
    [InlineData("path", "Contracts/{{loan.number.pdf")]
    [InlineData("path", "Contracts/loan}}.pdf")]
    [InlineData("path", "Contracts/{{loan number}}.pdf")]
    [InlineData("path", "/")]
    [InlineData("accept", "PDF, ZIP")]
    [InlineData("resultName", "iteration")]
    public void A_setting_the_Worker_can_not_use_is_refused(string field, string value) =>
        Assert.Contains(Issues(Config(field, value)), i => i.Severity == GraphValidator.Error && i.NodeId == "get" && i.Field == field);

    [Fact]
    public void An_AI_step_must_name_a_step_that_found_its_file()
    {
        Assert.Contains(Issues(Config(), file: ""), i => i.NodeId == "prompt" && i.Field == "azureBlobFile");
        Assert.Contains(Issues(Config(), file: "other"), i => i.NodeId == "prompt" && i.Field == "azureBlobFile");
        Assert.Contains(Issues(Config(), port: "not-found"), i => i.NodeId == "prompt" && i.Field == "azureBlobFile");
    }

    [Fact]
    public void Values_are_put_in_the_path_as_one_part_of_a_name()
    {
        Assert.Equal(("Contracts/L-1 & co/7.pdf", 0), Resolved("Contracts/{{a}}/{{b}}.pdf", """{ "a": "L-1 & co", "b": 7 }"""));
        Assert.Equal(("Contracts/what? 5*.pdf", 0), Resolved("Contracts/{{a}}.pdf", """{ "a": "what? 5*" }""")); // Azure allows these
        Assert.Equal((null, 1), Resolved("Contracts/{{a}}.pdf", """{ "a": "x/y" }"""));
        Assert.Equal((null, 1), Resolved("Contracts/{{a}}.pdf", """{ "a": null }"""));
        Assert.Equal((null, 1), Resolved("Contracts/{{a}}.pdf", """{ "a": [1] }"""));
        Assert.Equal((null, 1), Resolved("Contracts/{{a}}/x.pdf", """{ "a": ".." }"""));
        Assert.Equal((null, 1), Resolved("Contracts/.{{a}}/x.pdf", """{ "a": "." }""")); // together they would go up a folder
        Assert.Equal((null, 1), Resolved("{{a}}.pdf", $$"""{ "a": "{{new string('x', 400)}}" }"""));

        static (string?, int) Resolved(string template, string data)
        {
            var (path, issues) = AzureBlobFileSettings.PathTemplate.Resolve(template, Json(data));
            return (path, issues.Count);
        }
    }

    [Fact]
    public void An_issue_never_shows_the_value() =>
        Assert.DoesNotContain("private", JsonSerializer.Serialize(AzureBlobFileSettings.PathTemplate.Resolve("{{a}}.pdf", Json("""{ "a": "private/name" }""")).Issues), StringComparison.Ordinal);

    [Theory]
    [InlineData("PDF, CSV", true)]
    [InlineData("CSV", false)]
    public void Only_a_step_that_may_find_a_PDF_gives_an_email_its_attachment(string accept, bool gives)
    {
        var issues = Validate(new JsonObject
        {
            ["nodes"] = new JsonArray(Trigger(), Node("get", NodeCatalog.GetAzureBlobFile, Config("accept", accept)), Node("send", "send-email", new JsonObject { ["attach"] = "html-and-document" })),
            ["edges"] = new JsonArray(Edge("trigger", "out", "get"), Edge("get", "found", "send")),
        });
        Assert.Contains(issues, i => i.Code == "email.no_html");
        Assert.Equal(!gives, issues.Any(i => i.Code == "email.no_document"));
    }

    [Fact]
    public void A_test_run_really_reads() => Assert.False(TestRunStep.Simulates(true, NodeCatalog.GetAzureBlobFile, Json("{}")));
}
