using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Run AI prompt node (ADR 0089): catalog entry, settings, and the rule about who reviews the answer.</summary>
public sealed class AiPromptNodeTests
{
    private static JsonObject Prompt(string review = "always", string answer = "urgency: choice(low, high) required", string prompt = "Rate {{note}}.", string source = "none") => new()
    {
        ["connection"] = "model-server", ["model"] = "qwen2.5:3b", ["prompt"] = prompt, ["source"] = source, ["attachment"] = 1, ["answer"] = answer, ["review"] = review,
        ["resultName"] = "answer", ["timeoutSeconds"] = 60,
    };

    private static JsonObject Node(string id, string type, JsonNode config) => new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    private static JsonObject Edge(string source, string port, string target) => new() { ["id"] = $"{source}-{port}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>trigger → ask; each connected output goes to a Human review of the given field, or to an If / else ("if").</summary>
    private static List<WorkflowIssueDto> Issues(JsonObject config, string? answered = "answer", string? needsReview = null, JsonObject? extra = null)
    {
        var nodes = new JsonArray(Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }), Node("ask", "ai-prompt", config));
        var edges = new JsonArray(Edge("trigger", "out", extra is null ? "ask" : "extra"));
        if (extra is not null)
        {
            nodes.Add(extra);
            edges.Add(Edge("extra", "success", "ask"));
        }

        foreach (var (port, to) in new[] { ("answered", answered), ("needs-review", needsReview) })
        {
            if (to is not null)
            {
                nodes.Add(to == "if"
                    ? Node("to-" + port, "if-else", JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "answer.urgency", "op": "is-not-empty", "compare": "value", "value": "" } ] }""")!)
                    : Node("to-" + port, "human-review", new JsonObject { ["field"] = to, ["reviewer"] = "operator", ["escalateAfter"] = "24h" }));
                edges.Add(Edge("ask", port, "to-" + port));
            }
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.NodeId == "ask")];
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config, string? answered = "answer", string? needsReview = null) =>
        [.. Issues(config, answered, needsReview).Where(i => i.Severity == GraphValidator.Error)];

    [Fact]
    public void Catalog_has_the_node_and_its_default_settings_are_readable()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "ai-prompt");
        Assert.Equal(("ai", "Run AI prompt"), (type.Category, type.Label));
        Assert.Equal(["answered", "needs-review", "failed"], type.Outputs.Select(p => p.Id));
        var defaults = JsonNode.Parse(type.Defaults.GetRawText())!.AsObject();
        defaults["connection"] = "model-server";
        defaults["model"] = "m";
        Assert.Empty(Errors(defaults));
        Assert.Contains("{{customer.name}}", type.ConfigSchema.GetProperty("properties").GetProperty("prompt").GetProperty("description").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Both_outputs_must_go_straight_to_a_review_of_the_answer()
    {
        Assert.Empty(Errors(Prompt(), "answer", "answer"));
        Assert.Equal(("prompt.review_required", "answered"), Errors(Prompt(), "if").Select(i => (i.Code, i.Port)).Single());
        Assert.Equal(("prompt.review_required", "needs-review"), Errors(Prompt(), "answer", "if").Select(i => (i.Code, i.Port)).Single());
        Assert.Contains("'answer'", Assert.Single(Errors(Prompt(), "other")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_fixed_choices_may_go_on_without_a_review_and_the_author_is_warned()
    {
        var issues = Issues(Prompt("not-needed", "urgency: choice(low, high)\nfee: yes-no"), "if", "if");
        Assert.DoesNotContain(issues, i => i.Severity == GraphValidator.Error);
        Assert.Contains(issues, i => i.Code == "prompt.not_reviewed" && i.Severity == GraphValidator.Warning);
        Assert.Equal("prompt.review_text", Assert.Single(Errors(Prompt("not-needed", "urgency: choice(low, high)\nwhy: text"), "if")).Code);
    }

    [Fact]
    public void Bad_settings_are_errors_on_their_field()
    {
        Assert.Equal("prompt", Assert.Single(Errors(Prompt(prompt: "Rate {{note"))).Field);
        Assert.Equal("prompt", Assert.Single(Errors(Prompt(prompt: "Write a poem."))).Field); // the model would get no data
        Assert.Equal("answer", Assert.Single(Errors(Prompt(answer: "urgency: maybe"))).Field);
        Assert.Equal("source", Assert.Single(Errors(Prompt(source: "upload"))).Field); // the workflow has no File upload input
    }

    [Fact]
    public void A_prompt_that_names_the_generated_pdf_password_is_warned_about()
    {
        var protect = Node("extra", "protect-pdf", JsonNode.Parse(NodeCatalog.Find("protect-pdf")!.Defaults.GetRawText())!);
        Assert.Contains(Issues(Prompt(prompt: "Rate {{protection}}."), extra: protect), i => i.Code == "protect.password_used_elsewhere");
    }
}
