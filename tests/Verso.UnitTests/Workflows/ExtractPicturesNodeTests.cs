using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>Extract fields' "Scanned pages" setting (ADR 0090): its default, and the rule that a person reviews what was read from a picture.</summary>
public sealed class ExtractPicturesNodeTests
{
    private static JsonObject Node(string id, string type, JsonNode config) => new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    private static JsonObject Edge(string source, string port, string target) => new() { ["id"] = $"{source}-{port}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>File upload → extract; 'needs-review' goes to a Human review of the given field, to an Approval ("approval"), or nowhere.</summary>
    private static List<WorkflowIssueDto> Errors(string? reading, string? needsReview)
    {
        var config = JsonNode.Parse(NodeCatalog.All.Single(t => t.Type == "ai-extract").Defaults.GetRawText())!.AsObject();
        (config["connection"], config["model"]) = ("model-server", "vision");
        config.Remove("reading");
        if (reading is not null)
        {
            config["reading"] = reading;
        }

        var nodes = new JsonArray(
            Node("trigger", "file-upload", new JsonObject { ["accept"] = "PDF", ["maxSize"] = "1mb", ["who"] = "staff" }),
            Node("extract", "ai-extract", config),
            Node("done", "if-else", JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "extracted.total", "op": "is-not-empty", "compare": "value", "value": "" } ] }""")!));
        var edges = new JsonArray(Edge("trigger", "out", "extract"), Edge("extract", "extracted", "done"));
        if (needsReview is not null)
        {
            nodes.Add(needsReview == "approval"
                ? Node("check", "approval", new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" })
                : Node("check", "human-review", new JsonObject { ["field"] = needsReview, ["reviewer"] = "operator", ["escalateAfter"] = "24h" }));
            edges.Add(Edge("extract", "needs-review", "check"));
            edges.Add(Edge("check", "approved", "done"));
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.NodeId == "extract" && i.Severity == GraphValidator.Error)];
    }

    [Fact]
    public void A_new_step_reads_printed_text_and_the_ocr_setting_shows_only_then()
    {
        var type = NodeCatalog.All.Single(t => t.Type == "ai-extract");
        Assert.Equal("text", type.Defaults.GetProperty("reading").GetString());
        var properties = type.ConfigSchema.GetProperty("properties");
        Assert.Equal(["text", "pictures"], properties.GetProperty("reading").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("pictures", properties.GetProperty("ocrReview").GetProperty("x-showWhen").GetProperty("notEquals").GetString());
    }

    [Theory]
    [InlineData("extracted", null)]
    [InlineData(null, "connect 'Needs review' straight to a Human review")]
    [InlineData("approval", "connect 'Needs review' straight to a Human review")]
    [InlineData("other", "'extracted'")]
    public void Handwriting_needs_a_human_review_of_the_values(string? needsReview, string? message)
    {
        var errors = Errors("pictures", needsReview);
        if (message is null)
        {
            Assert.Empty(errors);
            return;
        }

        var error = Assert.Single(errors);
        Assert.Equal(("extract.review_required", "needs-review"), (error.Code, error.Port));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text")]
    [InlineData(null)] // every step saved before
    public void Printed_text_needs_none(string? reading) => Assert.Empty(Errors(reading, null));

    [Fact]
    public void An_unknown_reading_is_an_error() => Assert.NotEmpty(Errors("guess", "extracted"));
}
