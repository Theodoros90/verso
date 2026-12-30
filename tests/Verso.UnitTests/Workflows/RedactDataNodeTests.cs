using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Redact data node (ADR 0094): catalog entry, settings, the review a model's copy needs, and the warnings about the original values.</summary>
public sealed class RedactDataNodeTests
{
    private static JsonObject Redact(bool model = false, string values = "text = complaint.text", string known = "customer.name", string review = "always", string resultName = "redacted", string patterns = "", bool rules = true) => new()
    {
        ["values"] = values, ["known"] = known.Length == 0 ? new JsonArray() : new JsonArray(known), ["patterns"] = patterns,
        ["findIban"] = rules, ["findCard"] = rules, ["findEmail"] = rules, ["findNumbers"] = rules,
        ["useModel"] = model, ["connection"] = model ? "model-server" : "", ["model"] = model ? "qwen2.5:3b" : "", ["instructions"] = "", ["review"] = review, ["style"] = "label",
        ["resultName"] = resultName, ["timeoutSeconds"] = 60,
    };

    private static JsonObject Node(string id, string type, JsonNode config) => new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    private static JsonObject Edge(string source, string port, string target) => new() { ["id"] = $"{source}-{port}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    private static JsonNode If() => JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "redacted.text", "op": "is-not-empty", "compare": "value", "value": "" } ] }""")!;

    /// <summary>trigger → redact; 'done' goes to <paramref name="done"/> (a review of that field, or "if"), 'needs-review' to a review of its own unless null. <paramref name="after"/> follows 'done'.</summary>
    private static List<WorkflowIssueDto> Issues(JsonObject config, string done = "if", string? unsure = null, JsonObject? after = null, string from = "done")
    {
        JsonObject Target(string id, string what) => what == "if" ? Node(id, "if-else", If()) : Node(id, "human-review", new JsonObject { ["field"] = what, ["reviewer"] = "operator", ["escalateAfter"] = "24h" });
        var nodes = new JsonArray(Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }), Node("redact", "redact-data", config));
        var edges = new JsonArray(Edge("trigger", "out", "redact"));
        if (after is not null)
        {
            nodes.Add(after);
            edges.Add(Edge("redact", from, "after"));
        }

        if (after is null || from != "done")
        {
            nodes.Add(Target("first", done));
            edges.Add(Edge("redact", "done", "first"));
        }

        if (unsure is not null)
        {
            nodes.Add(Target("second", unsure));
            edges.Add(Edge("redact", "needs-review", "second"));
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.NodeId is "redact" or "after")];
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config, string done = "if", string? unsure = null) => [.. Issues(config, done, unsure).Where(i => i.Severity == GraphValidator.Error)];

    [Fact]
    public void Catalog_has_the_node_and_its_default_settings_are_valid()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "redact-data");
        Assert.Equal(("ai", "Redact data"), (type.Category, type.Label));
        Assert.Equal([("done", true), ("needs-review", false), ("failed", false)], type.Outputs.Select(p => (p.Id, p.Required)));
        Assert.Empty(Errors(JsonNode.Parse(type.Defaults.GetRawText())!.AsObject()));
    }

    [Fact]
    public void Exact_rules_alone_need_no_review_and_never_mention_the_unused_output() =>
        Assert.Equal(["failed"], Issues(Redact()).Select(i => i.Port)); // only the usual warning that 'Failed' ends the run

    [Theory]
    [InlineData("always", "redacted", "redacted", 0)]
    [InlineData("always", "if", "redacted", 1)]
    [InlineData("always", "complaint", "redacted", 1)]
    [InlineData("always", "redacted", "if", 1)]
    [InlineData("when-unsure", "if", "redacted", 0)]
    [InlineData("when-unsure", "if", "if", 1)]
    public void A_models_copy_goes_straight_to_a_review(string review, string done, string unsure, int errors)
    {
        var found = Errors(Redact(model: true, review: review), done, unsure);
        Assert.Equal(errors, found.Count);
        Assert.All(found, i => Assert.Equal("redact.review_required", i.Code));
        Assert.Equal(review == "when-unsure", Issues(Redact(model: true, review: review), done, unsure).Any(i => i.Code == "redact.not_reviewed"));
    }

    [Fact]
    public void With_a_model_the_needs_review_output_must_be_connected() =>
        Assert.Equal(("port.unconnected", "needs-review"), Errors(Redact(model: true), "redacted").Select(i => (i.Code, i.Port)).Single());

    [Fact]
    public void Bad_settings_are_errors_on_their_field()
    {
        Assert.Equal("values", Assert.Single(Errors(Redact(values: "complaint.text"))).Field);
        Assert.Equal("values", Assert.Single(Errors(Redact(values: ""))).Field);
        Assert.Equal("patterns", Assert.Single(Errors(Redact(patterns: "code = #"))).Field);
        Assert.Equal("resultName", Assert.Single(Errors(Redact(resultName: "complaint"))).Field); // would replace the original
        Assert.Equal("resultName", Assert.Single(Errors(Redact(resultName: "customer"))).Field);
        Assert.Equal("resultName", Assert.Single(Errors(Redact(resultName: "iteration"))).Field);
        Assert.Equal("findIban", Assert.Single(Errors(Redact(known: "", rules: false))).Field);
        var noModel = Redact(model: true);
        noModel["connection"] = "";
        noModel["model"] = "";
        Assert.Equal(["connection", "model"], Errors(noModel, "redacted", "redacted").Select(i => i.Field));
    }

    [Theory]
    [InlineData("complaint.text", true)]
    [InlineData("complaint", true)] // the group that holds it
    [InlineData("customer.name", true)] // a known value
    [InlineData("redacted.text", false)]
    [InlineData("invoice.number", false)]
    public void A_later_AI_step_that_uses_the_original_is_warned_about(string path, bool warned)
    {
        var prompt = JsonNode.Parse(NodeCatalog.Find("ai-prompt")!.Defaults.GetRawText())!;
        prompt["prompt"] = $"Summarise {{{{{path}}}}}.";
        Assert.Equal(warned, Issues(Redact(), after: Node("after", "ai-prompt", prompt)).Any(i => i.Code == "redact.original_used" && i.NodeId == "after"));

        var draft = JsonNode.Parse(NodeCatalog.Find("ai-draft")!.Defaults.GetRawText())!;
        draft["facts"] = $"fact = {path}";
        Assert.Equal(warned, Issues(Redact(), after: Node("after", "ai-draft", draft)).Any(i => i.Code == "redact.original_used"));
        Assert.DoesNotContain(Issues(Redact(), after: Node("after", "ai-draft", draft.DeepClone()), from: "failed"), i => i.Code == "redact.original_used"); // nothing was masked there
    }

    [Fact]
    public void A_later_AI_step_that_reads_the_document_is_warned_about() =>
        Assert.Contains(Issues(Redact(), after: Node("after", "ai-classify", JsonNode.Parse(NodeCatalog.Find("ai-classify")!.Defaults.GetRawText())!)), i => i.Code == "redact.original_used");
}
