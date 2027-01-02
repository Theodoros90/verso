using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>ADR 0100: an EDI Parse step's message type and layout are checked when the workflow is validated, by the code the run uses.</summary>
public sealed class ParseEdiNodeTests
{
    private static readonly Guid TemplateId = Guid.Parse("01a1c000-0000-7000-8000-000000000100");

    private static List<WorkflowIssueDto> ParseErrors(JsonObject parseConfig)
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
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef> { [TemplateId] = new(TemplateId, "Commercial invoice", new HashSet<int> { 1 }) })
            .Issues.Where(i => i.NodeId == "parse" && i.Severity == GraphValidator.Error)];
    }

    private static JsonObject Defaults() => JsonNode.Parse(NodeCatalog.Find(NodeCatalog.ParseContent)!.Defaults.GetRawText())!.AsObject();

    [Fact]
    public void An_edi_step_needs_its_message_and_a_good_layout()
    {
        var config = Defaults();
        config["format"] = "edi";
        var message = Assert.Single(ParseErrors(config));
        Assert.Equal(("config.invalid", "ediMessage"), (message.Code, message.Field));

        config["ediMessage"] = "INVOIC";
        config["ediLayout"] = "number = BGM 2\ntotal = MOA 1.2 | money";
        var layout = Assert.Single(ParseErrors(config));
        Assert.Equal("ediLayout", layout.Field);
        Assert.StartsWith("Layout line 2:", layout.Message, StringComparison.Ordinal);

        config["ediLayout"] = "number = BGM 2\ntotal = MOA(1.1=77) 1.2 | number required";
        Assert.Empty(ParseErrors(config));
    }

    [Fact]
    public void The_edi_settings_are_ignored_for_other_formats_and_by_steps_saved_before()
    {
        var config = Defaults();
        Assert.Empty(ParseErrors(config));
        config["ediLayout"] = "not a layout";
        Assert.Empty(ParseErrors(config));
        foreach (var name in new[] { "ediMessage", "ediVersions", "ediLayout", "ediEncoding", "ediTest" })
        {
            config.Remove(name);
        }

        Assert.Empty(ParseErrors(config));
    }
}
