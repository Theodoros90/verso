using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>ADR 0069: a Fixed-width Parse step's layout is checked when the workflow is validated, by the code the run uses.</summary>
public sealed class ParseFixedWidthNodeTests
{
    private static readonly Guid TemplateId = Guid.Parse("01a1c000-0000-7000-8000-000000000069");

    private static WorkflowValidationDto Validate(JsonObject parseConfig)
    {
        var definition = GraphValidatorTests.InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Insert(1, new JsonObject
        {
            ["id"] = "parse", ["type"] = "parse", ["title"] = "Parse", ["position"] = new JsonObject { ["x"] = 130, ["y"] = 80 }, ["config"] = parseConfig.DeepClone(),
        });
        definition["edges"]![0]!["target"] = "parse";
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e0", "source": "parse", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef> { [TemplateId] = new(TemplateId, "Commercial invoice", new HashSet<int> { 1 }) });
    }

    private static JsonObject Defaults() => JsonNode.Parse(NodeCatalog.Find(NodeCatalog.ParseContent)!.Defaults.GetRawText())!.AsObject();

    [Fact]
    public void The_defaults_are_valid_and_offer_fixed_width_and_ebcdic()
    {
        Assert.DoesNotContain(Validate(Defaults()).Issues, i => i.Severity == GraphValidator.Error);
        var schema = NodeCatalog.Find(NodeCatalog.ParseContent)!.ConfigSchema.GetRawText();
        Assert.Contains("\"fixed\"", schema, StringComparison.Ordinal);
        Assert.Contains("\"ibm875\"", schema, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fixed_width_step_without_a_layout_or_with_a_bad_one_is_an_error_naming_the_setting()
    {
        var config = Defaults();
        config["format"] = "fixed";
        var empty = Assert.Single(Validate(config).Issues, i => i.NodeId == "parse" && i.Severity == GraphValidator.Error);
        Assert.Equal(("config.invalid", "layout"), (empty.Code, empty.Field));

        config["layout"] = "account = 1-14\namount = 15-27 | money";
        var bad = Assert.Single(Validate(config).Issues, i => i.NodeId == "parse" && i.Severity == GraphValidator.Error);
        Assert.StartsWith("Layout line 2:", bad.Message, StringComparison.Ordinal);

        config["layout"] = "[D = rows[]]\naccount = 2-15\n[T = trailer]\ncount = 2-9 | number";
        config["recordTypeAt"] = "1";
        config["checks"] = "trailer.count = count rows";
        Assert.DoesNotContain(Validate(config).Issues, i => i.Severity == GraphValidator.Error);
    }

    [Fact]
    public void A_layout_is_only_checked_for_fixed_width()
    {
        var config = Defaults();
        config["format"] = "csv";
        config["layout"] = "not a layout";
        Assert.DoesNotContain(Validate(config).Issues, i => i.Severity == GraphValidator.Error);
    }
}
