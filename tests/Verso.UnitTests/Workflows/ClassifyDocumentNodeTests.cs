using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Classify document node (ADR 0028): catalog entry, outputs from the categories, and the design-time checks of the graph validator.</summary>
public sealed class ClassifyDocumentNodeTests
{
    private static JsonObject Config(string source = "upload", string categories = "invoice: a supplier invoice\nstatement\nother", string resultName = "classification") => new()
    {
        ["connection"] = "model-server", ["model"] = "qwen2.5:1.5b", ["source"] = source, ["attachment"] = 1, ["categories"] = categories, ["resultName"] = resultName, ["timeoutSeconds"] = 60,
    };

    private static JsonObject Trigger(string type) => type == "file-upload"
        ? new JsonObject { ["id"] = "trigger", ["type"] = type, ["title"] = "Upload", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["accept"] = "PDF", ["maxSize"] = "1mb", ["who"] = "staff" } }
        : new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } };

    private static WorkflowValidationDto Validate(JsonObject config, string trigger = "file-upload", string port = "invoice")
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                Trigger(trigger),
                new JsonObject { ["id"] = "c", ["type"] = "ai-classify", ["title"] = "Classify", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "c", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "c", ["sourcePort"] = port, ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config, string trigger = "file-upload", string port = "invoice") =>
        [.. Validate(config, trigger, port).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "c")];

    [Fact]
    public void Catalog_has_the_node_in_the_ai_category_with_outputs_from_its_categories()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "ai-classify");

        Assert.Equal("ai", type.Category);
        Assert.Equal("Classify document", type.Label);
        Assert.Empty(type.Outputs); // like a Switch: the outputs come from the settings
        Assert.Equal(["invoice", "statement", "other", "unsure", "failed"], NodeCatalog.OutputsOf(type, type.Defaults).Select(p => p.Id));
        Assert.Equal(["connection", "model", "source", "categories", "resultName"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("attachment", type.ConfigSchema.GetProperty("properties").GetProperty("attachment").GetProperty("x-showWhen").GetProperty("equals").GetString());
    }

    [Fact]
    public void A_good_node_has_no_errors() => Assert.Empty(Errors(Config()));

    [Fact]
    public void A_bad_category_list_is_an_error_on_the_categories_setting()
    {
        var issue = Assert.Single(Errors(Config(categories: "invoice\nunsure"), port: "unsure"));
        Assert.Equal("categories", issue.Field);
        Assert.Contains("built-in output", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Iteration_is_refused_as_the_result_name() =>
        Assert.Equal("resultName", Assert.Single(Errors(Config(resultName: "iteration"))).Field);

    [Fact]
    public void The_source_must_fit_the_trigger()
    {
        var upload = Assert.Single(Errors(Config(source: "upload"), trigger: "api-trigger"));
        Assert.Equal("source", upload.Field);
        Assert.Contains("File upload", upload.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_connection_from_an_output_that_is_not_a_category_is_an_error() =>
        Assert.Contains(Validate(Config(), port: "contract").Issues, i => i.Severity == GraphValidator.Error);

    [Fact]
    public void Unconnected_outputs_warn_and_say_what_happens()
    {
        var warnings = Validate(Config()).Issues.Where(i => i.Severity != GraphValidator.Error && i.NodeId == "c").ToList();
        Assert.Contains(warnings, w => w.Port == "unsure" && w.Message.Contains("Rejected", StringComparison.Ordinal) && w.Message.Contains("Approval", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Port == "failed" && w.Message.Contains("Rejected", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Port == "statement" && w.Message.Contains("'statement'", StringComparison.Ordinal));
    }
}
