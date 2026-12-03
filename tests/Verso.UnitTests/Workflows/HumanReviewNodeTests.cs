using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Human review node (ADR 0029): catalog entry and the design-time checks of the graph validator.</summary>
public sealed class HumanReviewNodeTests
{
    private static WorkflowValidationDto Validate(JsonObject config, bool connectDeclined = false)
    {
        var edges = new JsonArray(
            new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "r", ["targetPort"] = "in" },
            new JsonObject { ["id"] = "e2", ["source"] = "r", ["sourcePort"] = "approved", ["target"] = "archive", ["targetPort"] = "in" });
        if (connectDeclined)
        {
            edges.Add(new JsonObject { ["id"] = "e3", ["source"] = "r", ["sourcePort"] = "rejected", ["target"] = "archive", ["targetPort"] = "in" });
        }

        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "file-upload", ["title"] = "Upload", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["accept"] = "PDF", ["maxSize"] = "1mb", ["who"] = "staff" } },
                new JsonObject { ["id"] = "r", ["type"] = "human-review", ["title"] = "Review", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = edges,
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static JsonObject Config(string field = "extracted") => new() { ["field"] = field, ["reviewer"] = "operator", ["escalateAfter"] = "24h", ["instructions"] = "Compare the total with the PDF.", ["attachment"] = 1 };

    [Fact]
    public void Catalog_has_the_node_in_the_ai_category_like_an_approval()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "human-review");

        Assert.Equal("ai", type.Category);
        Assert.Equal("Human review", type.Label);
        Assert.Equal(["approved", "rejected"], type.Outputs.Select(p => p.Id));
        Assert.Equal([true, false], type.Outputs.Select(p => p.Required));
        Assert.Equal(["field", "reviewer", "escalateAfter"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("extracted", type.Defaults.GetProperty("field").GetString());
    }

    [Fact]
    public void A_good_node_has_no_errors() =>
        Assert.DoesNotContain(Validate(Config()).Issues, i => i.Severity == GraphValidator.Error && i.NodeId == "r");

    [Theory]
    [InlineData("iteration")]
    [InlineData("not a field")]
    [InlineData("")]
    public void A_bad_field_is_an_error_on_the_field_setting(string field) =>
        Assert.Contains(Validate(Config(field)).Issues, i => i.Severity == GraphValidator.Error && i.NodeId == "r" && i.Field == "field");

    [Fact]
    public void An_unconnected_declined_output_warns_that_the_run_is_rejected()
    {
        Assert.Contains(Validate(Config()).Issues, i => i.NodeId == "r" && i.Port == "rejected" && i.Message.Contains("declined review", StringComparison.Ordinal));
        Assert.DoesNotContain(Validate(Config(), connectDeclined: true).Issues, i => i.NodeId == "r" && i.Port == "rejected");
    }
}
