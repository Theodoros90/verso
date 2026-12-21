using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Folder output node (ADR 0059): catalog entry and design-time checks.</summary>
public sealed class FolderOutputNodeTests
{
    private static JsonObject Config(string location = "customer-letters", string folder = "invoices/2026", string fileName = "INV-{{invoice.number}}.pdf", string ifExists = "fail") =>
        new() { ["location"] = location, ["folder"] = folder, ["fileName"] = fileName, ["ifExists"] = ifExists };

    private static WorkflowValidationDto Validate(JsonObject config)
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "f", ["type"] = "folder-output", ["title"] = "Folder", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "f", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "f", ["sourcePort"] = "saved", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config) =>
        [.. Validate(config).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "f")];

    [Fact]
    public void Catalog_HasTheStepInTheOutputGroupWithSavedAndFailedOutputs()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.FolderOutput);

        Assert.Equal("output", type.Category);
        Assert.Equal(["saved", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal(["location"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("fail", type.Defaults.GetProperty("ifExists").GetString());
    }

    [Fact]
    public void The_step_changes_the_outside_world_and_a_test_run_simulates_it()
    {
        using var config = JsonDocument.Parse("{}");
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.FolderOutput, config.RootElement));
        Assert.True(TestRunStep.Simulates(true, NodeCatalog.FolderOutput, config.RootElement));
        Assert.False(TestRunStep.Simulates(false, NodeCatalog.FolderOutput, config.RootElement));
        Assert.Equal("saved", TestRunStep.Port(NodeCatalog.FolderOutput, config.RootElement));
    }

    [Fact]
    public void A_good_step_has_no_errors() => Assert.Empty(Errors(Config()));

    [Fact]
    public void An_empty_sub_folder_and_file_name_are_fine() => Assert.Empty(Errors(Config(folder: "", fileName: "")));

    [Fact]
    public void A_sub_folder_with_slashes_around_it_is_fine() => Assert.Empty(Errors(Config(folder: "/invoices/2026/")));

    [Theory]
    [InlineData("Customer Letters")]
    [InlineData("a")]
    [InlineData("C:\\letters")]
    public void A_location_that_is_not_a_key_is_an_error_on_the_location(string location)
    {
        var errors = Errors(Config(location: location));

        Assert.Contains(errors, e => e.Field == "location");
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData(".hidden/x")]
    [InlineData("a//b")]
    public void A_sub_folder_that_leaves_the_location_is_an_error_on_the_folder(string folder)
    {
        var errors = Errors(Config(folder: folder));

        Assert.Contains(errors, e => e.Field == "folder");
    }

    [Theory]
    [InlineData("{{issuer.email}")]
    [InlineData("sub/INV.pdf")]
    public void A_file_name_template_that_cant_work_is_an_error_on_the_file_name(string fileName)
    {
        var errors = Errors(Config(fileName: fileName));

        Assert.Contains(errors, e => e.Field == "fileName");
    }

    [Fact]
    public void The_failed_output_unconnected_is_reported_as_ending_the_run_rejected()
    {
        var issues = Validate(Config()).Issues;

        Assert.Contains(issues, i => i.NodeId == "f" && i.Message.Contains("file name the data can't make", StringComparison.Ordinal));
    }

    [Fact]
    public void File_name_resolution_uses_the_data_and_falls_back_to_the_documents_name()
    {
        using var data = JsonDocument.Parse("""{ "invoice": { "number": "INV-7" } }""");

        Assert.Equal("INV-7.pdf", FolderOutputStep.ResolveFileName("{{invoice.number}}.pdf", data.RootElement, "doc.pdf").Name);
        Assert.Equal("doc.pdf", FolderOutputStep.ResolveFileName("", data.RootElement, "doc.pdf").Name);
        var (name, issues) = FolderOutputStep.ResolveFileName("{{invoice.missing}}.pdf", data.RootElement, "doc.pdf");
        Assert.Null(name);
        Assert.Contains("folder.value_missing", System.Text.Json.JsonSerializer.Serialize(issues), StringComparison.Ordinal);
    }
}
