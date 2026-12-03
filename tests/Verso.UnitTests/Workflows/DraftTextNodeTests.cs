using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Draft text node (ADR 0030): catalog entry, and the rule that its draft goes straight to a Human review.</summary>
public sealed class DraftTextNodeTests
{
    private static JsonObject Draft(string resultName = "draft", string facts = "customer = customer.name") => new()
    {
        ["connection"] = "model-server", ["model"] = "qwen2.5:1.5b", ["instructions"] = "A short cover note.", ["facts"] = facts, ["maxWords"] = 60, ["resultName"] = resultName, ["timeoutSeconds"] = 60,
    };

    /// <summary>trigger → draft → (drafted →) next; next is a Human review of <paramref name="reviewField"/>, or an If / else when null.</summary>
    private static WorkflowValidationDto Validate(JsonObject draft, string? reviewField = "draft")
    {
        var next = reviewField is null
            ? new JsonObject { ["id"] = "next", ["type"] = "if-else", ["title"] = "Next", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "draft.text", "op": "is-not-empty", "compare": "value", "value": "" } ] }""") }
            : new JsonObject { ["id"] = "next", ["type"] = "human-review", ["title"] = "Read the draft", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["field"] = reviewField, ["reviewer"] = "operator", ["escalateAfter"] = "24h" } };
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "d", ["type"] = "ai-draft", ["title"] = "Draft", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = draft },
                next),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "d", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "d", ["sourcePort"] = "drafted", ["target"] = "next", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject draft, string? reviewField = "draft") =>
        [.. Validate(draft, reviewField).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "d")];

    [Fact]
    public void Catalog_has_the_node_in_the_ai_category()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "ai-draft");

        Assert.Equal("ai", type.Category);
        Assert.Equal("Draft text", type.Label);
        Assert.Equal(["drafted", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal([true, false], type.Outputs.Select(p => p.Required));
        Assert.Equal(["connection", "model", "instructions", "facts", "resultName"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Contains("Human review", type.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_draft_followed_by_a_review_of_it_has_no_errors() => Assert.Empty(Errors(Draft()));

    [Fact]
    public void A_draft_that_does_not_go_to_a_human_review_is_an_error()
    {
        var issue = Assert.Single(Errors(Draft(), reviewField: null));
        Assert.Equal("draft.review_required", issue.Code);
        Assert.Equal("drafted", issue.Port);
        Assert.Contains("read by a person", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_review_of_another_field_is_an_error()
    {
        var issue = Assert.Single(Errors(Draft(resultName: "note"), reviewField: "draft"));
        Assert.Equal("draft.review_required", issue.Code);
        Assert.Contains("'note'", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_bad_facts_list_and_iteration_as_the_result_name_are_errors()
    {
        Assert.Equal("facts", Assert.Single(Errors(Draft(facts: "customer customer.name"))).Field);
        Assert.Contains(Errors(Draft(resultName: "iteration"), reviewField: "iteration"), i => i.Field == "resultName");
    }
}
