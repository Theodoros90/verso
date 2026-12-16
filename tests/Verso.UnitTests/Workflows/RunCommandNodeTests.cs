using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Run command node (ADR 0052): its catalog entry and the design-time checks against the shared database commands.</summary>
public sealed class RunCommandNodeTests
{
    private static readonly Dictionary<string, DatabaseCommandRef> Commands = new()
    {
        ["customer-by-id"] = new(true, ["id", "branch"]),
        ["rates"] = new(true, []),
        ["old"] = new(false, []),
    };

    private static JsonObject Node(string id, string type, JsonObject config) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    /// <summary>trigger → c → archive; the codes and fields of the errors.</summary>
    private static List<string> Errors(string command, string parameters = "", string resultName = "customer")
    {
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }),
            Node("c", "run-command", new JsonObject { ["command"] = command, ["parameters"] = parameters, ["resultName"] = resultName }),
            Node("archive", "archive", new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() }));
        var edges = new JsonArray(
            new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "c", ["targetPort"] = "in" },
            new JsonObject { ["id"] = "e2", ["source"] = "c", ["sourcePort"] = "found", ["target"] = "archive", ["targetPort"] = "in" });
        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>(), commands: Commands).Issues
            .Where(i => i.Severity == GraphValidator.Error && i.NodeId == "c").Select(i => $"{i.Code}:{i.Field}")];
    }

    [Fact]
    public void Catalog_HasTheNode_AndItChangesNothingOutside()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.RunCommand);
        Assert.Equal(["found", "not-found", "failed"], type.Outputs.Select(p => p.Id));
        Assert.False(type.ConfigSchema.GetProperty("properties").TryGetProperty("sql", out _));
        Assert.False(NodeCatalog.ChangesOutsideWorld(NodeCatalog.RunCommand, type.Defaults));
    }

    [Theory]
    [InlineData("customer-by-id", "id = customer.id\nbranch = branch.code")]
    [InlineData("rates", "")]
    public void AStepThatGivesWhatTheCommandNeeds_IsValid(string command, string parameters) => Assert.Empty(Errors(command, parameters));

    [Theory]
    [InlineData("nothing-here", "", "command.unknown:command")]
    [InlineData("old", "", "command.inactive:command")]
    [InlineData("customer-by-id", "id = customer.id", "config.invalid:parameters")]
    [InlineData("rates", "id = customer.id", "config.invalid:parameters")]
    [InlineData("rates", "id customer.id", "config.invalid:parameters")]
    public void AStepThatCannotRun_IsAnError(string command, string parameters, string expected) => Assert.Equal([expected], Errors(command, parameters));

    [Fact]
    public void TheLoopFieldIsReserved() => Assert.Equal(["config.invalid:resultName"], Errors("rates", resultName: "iteration"));

    [Fact]
    public void ABlankCommand_IsReportedOnce() => Assert.Equal(["config.required:command"], Errors(""));
}
