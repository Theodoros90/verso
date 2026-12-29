using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Check data with AI node (ADR 0091): catalog entry, settings, and the rule that a person decides about every problem.</summary>
public sealed class AiCheckNodeTests
{
    private static JsonObject Check(string rules = "required invoice.number", string resultName = "check", string[]? data = null, bool look = true) => new()
    {
        ["connection"] = "model-server", ["model"] = "qwen2.5:3b", ["data"] = new JsonArray([.. (data ?? ["invoice", "totals.net"]).Select(p => (JsonNode)p)]), ["rules"] = rules,
        ["lookMissing"] = look, ["lookInconsistent"] = look, ["lookImplausible"] = look, ["instructions"] = "", ["resultName"] = resultName, ["timeoutSeconds"] = 60,
    };

    private static JsonObject Node(string id, string type, JsonNode config) => new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    private static JsonObject Edge(string source, string port, string target) => new() { ["id"] = $"{source}-{port}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>trigger → (extra →) check; 'clean' ends in an If / else, 'issues' goes to a Human review of the given field, to an If / else ("if") or nowhere.</summary>
    private static List<WorkflowIssueDto> Issues(JsonObject config, string? review = "invoice", JsonObject? extra = null)
    {
        static JsonNode If() => JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "check.outcome", "op": "is-not-empty", "compare": "value", "value": "" } ] }""")!;
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }), Node("check", "ai-check", config), Node("end", "if-else", If()));
        var edges = new JsonArray(Edge("trigger", "out", extra is null ? "check" : "extra"), Edge("check", "clean", "end"));
        if (extra is not null)
        {
            nodes.Add(extra);
            edges.Add(Edge("extra", "success", "check"));
        }

        if (review is not null)
        {
            nodes.Add(review == "if" ? Node("decide", "if-else", If()) : Node("decide", "human-review", new JsonObject { ["field"] = review, ["reviewer"] = "operator", ["escalateAfter"] = "24h" }));
            edges.Add(Edge("check", "issues", "decide"));
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.NodeId == "check")];
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config, string? review = "invoice") => [.. Issues(config, review).Where(i => i.Severity == GraphValidator.Error)];

    [Fact]
    public void Catalog_has_the_node_and_its_default_settings_are_readable()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "ai-check");
        Assert.Equal(("ai", "Check data with AI"), (type.Category, type.Label));
        Assert.Equal([("clean", true), ("issues", true), ("failed", false)], type.Outputs.Select(p => (p.Id, p.Required)));
        var defaults = JsonNode.Parse(type.Defaults.GetRawText())!.AsObject();
        defaults["connection"] = "model-server";
        defaults["model"] = "m";
        Assert.Empty(Errors(defaults));
    }

    [Theory]
    [InlineData("invoice", null)]
    [InlineData("totals", null)] // the group a checked field belongs to
    [InlineData("check", null)] // decide only
    [InlineData("customer", "check.review_required")]
    [InlineData("if", "check.review_required")]
    public void Problems_must_go_straight_to_a_review_of_checked_data(string review, string? code) =>
        Assert.Equal(code is null ? [] : [(code, (string?)"issues")], Errors(Check(), review).Select(i => (i.Code, i.Port)));

    [Fact]
    public void The_issues_output_must_be_connected() => Assert.Equal("issues", Assert.Single(Errors(Check(), review: null)).Port);

    [Fact]
    public void Bad_settings_are_errors_on_their_field()
    {
        Assert.Equal("rules", Assert.Single(Errors(Check(rules: "totals.net is right"))).Field);
        Assert.Equal("resultName", Assert.Single(Errors(Check(resultName: "invoice"))).Field); // would replace the checked data
        Assert.Equal("resultName", Assert.Single(Errors(Check(resultName: "iteration"))).Field);
        Assert.Equal("lookMissing", Assert.Single(Errors(Check(look: false))).Field);
        Assert.Contains(Errors(Check(data: []), "check"), i => i.Field == "data");
        Assert.Contains(Errors(Check(data: ["not a path"]), "check"), i => i.Field!.StartsWith("data", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_exact_rules_the_author_is_warned()
    {
        Assert.Contains(Issues(Check(rules: " ")), i => i.Code == "check.no_rules" && i.Severity == GraphValidator.Warning);
        Assert.DoesNotContain(Issues(Check()), i => i.Code == "check.no_rules");
    }

    [Fact]
    public void Checking_the_generated_pdf_password_is_warned_about()
    {
        var protect = Node("extra", "protect-pdf", JsonNode.Parse(NodeCatalog.Find("protect-pdf")!.Defaults.GetRawText())!);
        Assert.Contains(Issues(Check(data: ["invoice", "protection"]), extra: protect), i => i.Code == "protect.password_used_elsewhere");
    }
}
