using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Upload to FTPS node (ADR 0080): catalog entry and design-time checks. The file-name and folder rules are those of <see cref="UploadSftpNodeTests"/>.</summary>
public sealed class UploadFtpsNodeTests
{
    private static JsonObject Config(string connection = "partner-ftps", string folder = "/in", string fileName = "INV-{{invoice.number}}.pdf") =>
        new() { ["connection"] = connection, ["folder"] = folder, ["fileName"] = fileName, ["ifExists"] = "fail" };

    private static WorkflowValidationDto Validate(JsonObject config)
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "s", ["type"] = "upload-ftps", ["title"] = "FTPS", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "s", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "s", ["sourcePort"] = "success", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config) =>
        [.. Validate(config).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "s")];

    private static JsonElement Element(JsonObject o) => JsonDocument.Parse(o.ToJsonString()).RootElement;

    [Fact]
    public void The_step_needs_an_ftps_connection_that_allows_uploads_and_has_no_simulated_mode()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.UploadFtps);
        var connection = type.ConfigSchema.GetProperty("properties").GetProperty("connection");

        Assert.Equal("ftps-connection", connection.GetProperty("x-widget").GetString());
        Assert.True(connection.GetProperty("x-requires-uploads").GetBoolean());
        Assert.Equal(["success", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal("fail", type.Defaults.GetProperty("ifExists").GetString());
        Assert.Equal("connection", Assert.Single(Errors(Config(connection: ""))).Field);
        Assert.Empty(Errors(Config()));
    }

    [Fact]
    public void It_changes_the_outside_world_and_is_simulated_in_a_test_run()
    {
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.UploadFtps, Element(Config())));
        Assert.True(TestRunStep.Simulates(true, NodeCatalog.UploadFtps, Element(Config())));
        Assert.False(TestRunStep.Simulates(false, NodeCatalog.UploadFtps, Element(Config())));
        Assert.Equal("success", TestRunStep.Port(NodeCatalog.UploadFtps, Element(Config())));
    }

    [Fact]
    public void A_bad_folder_or_file_name_is_an_error_on_its_field()
    {
        Assert.Equal("folder", Assert.Single(Errors(Config(folder: "/in/../etc"))).Field);
        Assert.Equal("fileName", Assert.Single(Errors(Config(fileName: "../{{invoice.number}}.pdf"))).Field);
    }

    [Fact]
    public void The_failed_port_note_explains_where_the_run_ends() =>
        Assert.Contains(Validate(Config()).Issues, i => i.NodeId == "s" && i.Port == "failed" && i.Message.Contains("Rejected", StringComparison.Ordinal));
}
