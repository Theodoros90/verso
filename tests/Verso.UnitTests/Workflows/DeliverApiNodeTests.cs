using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Deliver via API node (ADR 0041): catalog entry, design-time checks, the body kinds and the idempotency key.</summary>
public sealed class DeliverApiNodeTests
{
    private static JsonObject Config(string connection = "partner-api", string url = "", string path = "/customers/{{customer.id}}/documents", string body = "document", string dataPath = "", string resultName = "") =>
        new() { ["connection"] = connection, ["url"] = url, ["path"] = path, ["body"] = body, ["dataPath"] = dataPath, ["resultName"] = resultName, ["maxResponseKB"] = 64, ["timeoutSeconds"] = 30 };

    private static WorkflowValidationDto Validate(JsonObject config)
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "d", ["type"] = "deliver-api", ["title"] = "Deliver", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "d", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "d", ["sourcePort"] = "delivered", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config) =>
        [.. Validate(config).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "d")];

    private static JsonElement Element(JsonObject o) => JsonDocument.Parse(o.ToJsonString()).RootElement;

    [Fact]
    public void Catalog_HasTheConnectionDropdown_WithNone_AndDefaultsToASimulatedStep()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.DeliverApi);
        var connection = type.ConfigSchema.GetProperty("properties").GetProperty("connection");

        Assert.Equal("api-connection", connection.GetProperty("x-widget").GetString());
        Assert.True(connection.GetProperty("x-allow-none").GetBoolean());
        Assert.True(connection.GetProperty("x-requires-sending").GetBoolean());
        Assert.Equal(["delivered", "failed"], type.Outputs.Select(p => p.Id));
        Assert.False(type.ConfigSchema.TryGetProperty("required", out _)); // steps saved before have only a url
        Assert.Equal("", type.Defaults.GetProperty("connection").GetString());
        Assert.Equal("document", type.Defaults.GetProperty("body").GetString());
        Assert.False(DeliverApiStep.IsReal(type.Defaults));
    }

    [Fact]
    public void A_real_step_changes_the_outside_world_and_a_simulated_one_does_not()
    {
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.DeliverApi, Element(Config())));
        Assert.False(NodeCatalog.ChangesOutsideWorld(NodeCatalog.DeliverApi, Element(Config(connection: "", url: "https://api.partner.example/x"))));
    }

    [Fact]
    public void A_good_real_step_has_no_errors() => Assert.Empty(Errors(Config(body: "data", dataPath: "invoice", resultName: "delivery")));

    [Fact]
    public void A_simulated_step_saved_before_still_validates()
    {
        var saved = new JsonObject { ["url"] = "https://api.partner.example/documents" }; // the shape every step had before ADR 0041
        Assert.Empty(Errors(saved));
    }

    [Fact]
    public void A_step_with_neither_a_connection_nor_a_url_is_an_error_on_the_connection() =>
        Assert.Equal("connection", Assert.Single(Errors(Config(connection: "", url: ""))).Field);

    [Theory]
    [InlineData("")]
    [InlineData("documents")]
    [InlineData("/a/../b")]
    [InlineData("/a?x=1")]
    [InlineData("/x/{{customer.id")]
    public void A_real_step_needs_a_valid_path(string path) =>
        Assert.Contains(Errors(Config(path: path)), i => i.Field == "path");

    [Fact]
    public void A_bad_data_path_or_a_reserved_result_name_is_an_error()
    {
        Assert.Contains(Errors(Config(body: "data", dataPath: "not a path")), i => i.Field == "dataPath");
        Assert.Contains(Errors(Config(resultName: "iteration")), i => i.Field == "resultName");
        Assert.Empty(Errors(Config(body: "document", dataPath: "not a path"))); // not used when only the document is sent
    }

    [Fact]
    public void The_failed_port_note_explains_where_the_run_ends() =>
        Assert.Contains(Validate(Config()).Issues, i => i.NodeId == "d" && i.Port == "failed" && i.Message.Contains("Rejected", StringComparison.Ordinal));

    [Theory]
    [InlineData("document", "document")]
    [InlineData("data", "data")]
    [InlineData("document-and-data", "document-and-data")]
    [InlineData("", "document")]
    [InlineData("other", "document")]
    public void Body_kind_defaults_to_the_document(string body, string expected) => Assert.Equal(expected, DeliverApiStep.Body(Element(Config(body: body))));

    private static JsonObject With(JsonObject config, params (string Name, string Value)[] settings)
    {
        foreach (var (name, value) in settings)
        {
            config[name] = value;
        }

        return config;
    }

    [Theory]
    [InlineData("", "POST")]
    [InlineData("PUT", "PUT")]
    [InlineData("PATCH", "PATCH")]
    [InlineData("DELETE", "DELETE")]
    public void Method_defaults_to_post_and_a_delete_has_no_body(string method, string expected)
    {
        var config = Element(With(Config(body: "document-and-data"), ("method", method)));

        Assert.Equal(expected, DeliverApiStep.Method(config));
        Assert.Equal(expected == "DELETE" ? "none" : "document-and-data", DeliverApiStep.Body(config));
        Assert.Equal(expected != "DELETE", DeliverApiStep.NeedsDocument(config));
    }

    [Fact]
    public void A_method_not_on_the_list_is_an_error() => Assert.NotEmpty(Errors(With(Config(), ("method", "GET"))));

    [Fact]
    public void The_default_json_is_valid_and_sends_the_document()
    {
        var json = NodeCatalog.Find(NodeCatalog.DeliverApi)!.Defaults.GetProperty("json").GetString()!;
        var config = With(Config(body: "json"), ("json", json));

        Assert.Empty(Errors(config));
        Assert.True(DeliverApiStep.SendsDocument(Element(config)));
    }

    [Theory]
    [InlineData("{ \"a\": {{invoice.number}} }", false, false)]
    [InlineData("{ \"a\": \"{{verso.document.sha256}}\" }", true, false)]
    [InlineData("{ \"a\": \"{{ verso.document.content }}\" }", true, true)]
    public void Json_needs_the_document_only_when_it_uses_it(string json, bool needs, bool sends)
    {
        var config = With(Config(body: "json"), ("json", json));

        Assert.Empty(Errors(config));
        Assert.Equal(needs, DeliverApiStep.NeedsDocument(Element(config)));
        Assert.Equal(sends, DeliverApiStep.SendsDocument(Element(config)));
    }

    [Fact]
    public void Generate_json_still_refuses_the_document_values() =>
        Assert.Equal("json.reserved_unknown", JsonDocumentTemplate.Parse("{ \"a\": \"{{verso.document.content}}\" }").Problem?.Code);

    [Theory]
    [InlineData("json", "")]
    [InlineData("json", "{ \"a\": ")]
    [InlineData("json", "{ \"a\": \"{{verso.unknown}}\" }")]
    [InlineData("formFields", "no equals sign")]
    [InlineData("formFields", "bad name\" = x")]
    [InlineData("formFields", "a = {{not a path}}")]
    [InlineData("formFields", "a = {{customer.id")]
    [InlineData("formFields", "a = {{verso.document.content}}")]
    public void A_bad_json_or_form_is_an_error_only_when_it_is_used(string field, string text)
    {
        var body = field == "json" ? "json" : "form";
        Assert.Contains(Errors(With(Config(body: body), (field, text))), i => i.Field == field);
        Assert.Empty(Errors(With(Config(), (field, text))));
    }

    [Fact]
    public void A_form_has_at_most_30_fields_and_names_may_repeat()
    {
        Assert.Null(DeliverApiStep.ParseForm(string.Join('\n', Enumerable.Repeat("tag[] = x", 30))).Problem);
        Assert.NotNull(DeliverApiStep.ParseForm(string.Join('\n', Enumerable.Repeat("tag[] = x", 31))).Problem);
    }

    [Fact]
    public void A_file_name_cant_break_out_of_its_header()
    {
        var (body, _) = DeliverApiStep.Multipart([], "file", "a\"\r\nX-Evil: 1.pdf", "application/pdf", [1], "b");

        Assert.Contains("filename=\"a%22%0D%0AX-Evil: 1.pdf\"\r\n", System.Text.Encoding.UTF8.GetString(body), StringComparison.Ordinal);
    }

    [Fact]
    public void The_idempotency_key_is_stable_per_run_step_and_item()
    {
        var id = Guid.NewGuid();
        var key = DeliverApiStep.IdempotencyKey(id, "d", 0);

        Assert.Matches("^verso-[0-9a-f]{32}$", key);
        Assert.Equal(key, DeliverApiStep.IdempotencyKey(id, "d", 0));
        Assert.NotEqual(key, DeliverApiStep.IdempotencyKey(id, "d", 1));
        Assert.NotEqual(key, DeliverApiStep.IdempotencyKey(id, "e", 0));
        Assert.NotEqual(key, DeliverApiStep.IdempotencyKey(Guid.NewGuid(), "d", 0));
    }
}
