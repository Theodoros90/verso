using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Extract fields node (ADR 0027): catalog entry and the design-time checks of the graph validator (fields, result name, trigger fit).</summary>
public sealed class ExtractFieldsNodeTests
{
    private static JsonObject Config(string source = "upload", string fields = "invoiceNumber: text required\ntotal: number", string resultName = "extracted", string model = "qwen2.5:7b-instruct") => new()
    {
        ["connection"] = "model-server", ["model"] = model, ["source"] = source, ["attachment"] = 1, ["fields"] = fields, ["resultName"] = resultName, ["timeoutSeconds"] = 60,
    };

    private static JsonObject Trigger(string type) => type switch
    {
        "file-upload" => new JsonObject { ["id"] = "trigger", ["type"] = type, ["title"] = "Upload", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["accept"] = "PDF", ["maxSize"] = "1mb", ["who"] = "staff" } },
        _ => new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
    };

    private static WorkflowValidationDto Validate(JsonObject config, string trigger = "file-upload")
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                Trigger(trigger),
                new JsonObject { ["id"] = "x", ["type"] = "ai-extract", ["title"] = "Extract", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "x", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "x", ["sourcePort"] = "extracted", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config, string trigger = "file-upload") =>
        [.. Validate(config, trigger).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "x")];

    [Fact]
    public void Catalog_has_the_node_in_the_ai_category_with_its_ports_and_settings()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "ai-extract");

        Assert.Equal("ai", type.Category);
        Assert.Equal("Extract fields", type.Label);
        Assert.Equal(["extracted", "needs-review", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal([true, false, false], type.Outputs.Select(p => p.Required));
        var properties = type.ConfigSchema.GetProperty("properties");
        Assert.Equal("ai-connection", properties.GetProperty("connection").GetProperty("x-widget").GetString());
        Assert.Equal("ai-model", properties.GetProperty("model").GetProperty("x-widget").GetString());
        Assert.Equal(["upload", "attachment", "sharepoint", "azure-blob", "s3"], properties.GetProperty("source").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("attachment", properties.GetProperty("attachment").GetProperty("x-showWhen").GetProperty("equals").GetString());
        Assert.Equal(120, properties.GetProperty("timeoutSeconds").GetProperty("maximum").GetInt32());
        Assert.Equal(["connection", "model", "source", "fields", "resultName"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("upload", type.Defaults.GetProperty("source").GetString());
    }

    [Fact]
    public void A_good_node_has_no_errors() => Assert.Empty(Errors(Config()));

    [Fact]
    public void A_bad_field_list_is_an_error_on_the_fields_setting()
    {
        var issue = Assert.Single(Errors(Config(fields: "invoiceNumber: money")));
        Assert.Equal("fields", issue.Field);
        Assert.Contains("text, number or date", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Iteration_is_refused_as_the_result_name() =>
        Assert.Equal("resultName", Assert.Single(Errors(Config(resultName: "iteration"))).Field);

    [Fact]
    public void A_model_name_with_spaces_is_refused_by_the_schema() =>
        Assert.Equal("model", Assert.Single(Errors(Config(model: "my model"))).Field);

    [Fact]
    public void The_source_must_fit_the_trigger()
    {
        var upload = Assert.Single(Errors(Config(source: "upload"), trigger: "api-trigger"));
        Assert.Equal("source", upload.Field);
        Assert.Contains("File upload", upload.Message, StringComparison.Ordinal);

        var attachment = Assert.Single(Errors(Config(source: "attachment"), trigger: "file-upload"));
        Assert.Equal("source", attachment.Field);
        Assert.Contains("Email inbox", attachment.Message, StringComparison.Ordinal);
    }

    /// <summary>ADR 0055: with a File upload and an API submission both leading to the step, the uploaded file is missing from API runs.</summary>
    [Fact]
    public void With_several_inputs_every_input_reaching_the_step_must_give_the_file()
    {
        static JsonObject Definition(bool sharedPath)
        {
            var api = Trigger("api-trigger");
            api["id"] = "api";
            var definition = new JsonObject
            {
                ["nodes"] = new JsonArray(
                    Trigger("file-upload"), api,
                    new JsonObject { ["id"] = "x", ["type"] = "ai-extract", ["title"] = "Extract", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = Config() },
                    new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
                ["edges"] = new JsonArray(
                    new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "x", ["targetPort"] = "in" },
                    new JsonObject { ["id"] = "e2", ["source"] = "x", ["sourcePort"] = "extracted", ["target"] = "archive", ["targetPort"] = "in" },
                    new JsonObject { ["id"] = "e3", ["source"] = "api", ["sourcePort"] = "out", ["target"] = sharedPath ? "x" : "archive", ["targetPort"] = "in" }),
            };
            return definition;
        }

        List<WorkflowIssueDto> ErrorsOf(JsonObject definition)
        {
            using var doc = JsonDocument.Parse(definition.ToJsonString());
            var parsed = WorkflowDefinitionParser.Parse(doc.RootElement).Definition!;
            return [.. GraphValidator.Validate(parsed, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.Severity == GraphValidator.Error)];
        }

        var shared = Assert.Single(ErrorsOf(Definition(sharedPath: true)));
        Assert.Equal(("x", "source"), (shared.NodeId, shared.Field));
        Assert.Contains("'Trigger'", shared.Message, StringComparison.Ordinal);
        Assert.Empty(ErrorsOf(Definition(sharedPath: false))); // the API path goes around the step
    }

    [Fact]
    public void Unconnected_review_and_failed_ports_warn_that_the_run_is_rejected()
    {
        var warnings = Validate(Config()).Issues.Where(i => i.Severity != GraphValidator.Error && i.NodeId == "x").ToList();
        Assert.Contains(warnings, w => w.Port == "needs-review" && w.Message.Contains("Approval", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Port == "failed" && w.Message.Contains("Rejected", StringComparison.Ordinal));
    }
}
