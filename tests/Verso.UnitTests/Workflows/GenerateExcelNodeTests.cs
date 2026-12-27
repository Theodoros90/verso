using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>Design-time checks of Generate Excel: a list with columns (ADR 0065) or an Excel template (ADR 0078).</summary>
public sealed class GenerateExcelNodeTests
{
    private static List<WorkflowIssueDto> Errors(JsonObject config, IReadOnlyDictionary<string, bool>? templates = null)
    {
        static JsonObject Node(string id, string type, JsonObject config) =>
            new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }),
                Node("excel", "generate-excel", config),
                Node("archive", "archive", new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "excel", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "excel", ["sourcePort"] = "success", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>(), excelTemplates: templates).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "excel")];
    }

    private static JsonObject Template(string key) => new() { ["source"] = "template", ["template"] = key, ["fileName"] = "a.xlsx" };

    [Fact]
    public void AStepSavedBeforeTemplates_IsStillAListWithColumns()
    {
        Assert.Empty(Errors(new JsonObject { ["list"] = "rows", ["columns"] = "Name = name", ["fileName"] = "a.xlsx" }));
        Assert.Equal(["columns", "list"], Errors(new JsonObject { ["fileName"] = "a.xlsx" }).Select(i => i.Field).Order());
    }

    [Fact]
    public void TheDefaultsOfANewStep_AreValid()
    {
        var defaults = JsonNode.Parse(NodeCatalog.All.Single(t => t.Type == "generate-excel").Defaults.GetRawText())!.AsObject();
        Assert.Empty(Errors(defaults));
    }

    [Fact]
    public void ATemplateStep_NeedsAnActiveTemplate_AndNoListOrColumns()
    {
        var templates = new Dictionary<string, bool> { ["statement"] = true, ["old"] = false };

        Assert.Empty(Errors(Template("statement"), templates));
        Assert.Equal(("config.required", "template"), Code(Errors(Template(""), templates)));
        Assert.Equal(("excel.template_inactive", "template"), Code(Errors(Template("old"), templates)));
        Assert.Equal(("excel.template_unknown", "template"), Code(Errors(Template("missing"), templates)));
        Assert.Equal(("excel.template_unknown", "template"), Code(Errors(Template("statement"))));

        static (string, string?) Code(List<WorkflowIssueDto> issues)
        {
            var issue = Assert.Single(issues);
            return (issue.Code, issue.Field);
        }
    }
}
