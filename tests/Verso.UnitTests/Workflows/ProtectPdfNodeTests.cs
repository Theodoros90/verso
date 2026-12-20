using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Rendering.Binding;

namespace Verso.UnitTests.Workflows;

/// <summary>The Protect PDF step (ADR 0056): catalog entry, design-time checks and the data-built password.</summary>
public sealed class ProtectPdfNodeTests
{
    private static JsonObject Node(string id, string type, JsonObject config) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    private static JsonObject Edge(string source, string port, string target) =>
        new() { ["id"] = $"{source}-{target}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    private static JsonObject Protect(JsonObject? over = null)
    {
        var config = new JsonObject { ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection", ["allowPrint"] = true, ["allowCopy"] = false, ["fileName"] = "" };
        foreach (var (k, v) in over ?? [])
        {
            config[k] = v?.DeepClone();
        }

        return config;
    }

    private static JsonObject Email(string body, string attach) =>
        new() { ["to"] = "a@example.test", ["subject"] = "Hello", ["body"] = body, ["attach"] = attach };

    /// <summary>trigger → protect → (the given steps in a chain, each from the previous one's first output).</summary>
    private static WorkflowValidationDto Validate(JsonObject protect, params (string Id, string Type, JsonObject Config)[] chain)
    {
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }),
            Node("protect", "protect-pdf", protect));
        var edges = new JsonArray(Edge("trigger", "out", "protect"));
        var previous = ("protect", "success");
        foreach (var (id, type, config) in chain)
        {
            nodes.Add(Node(id, type, config));
            edges.Add(Edge(previous.Item1, previous.Item2, id));
            previous = (id, NodeCatalog.Find(type)!.Outputs is { Count: > 0 } outs ? outs[0].Id : "out");
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static JsonObject ArchiveConfig() => new() { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Catalog_has_protect_pdf_with_success_and_failed_ports_and_produces_a_document()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.ProtectPdf);

        Assert.Equal("doc", type.Category);
        Assert.Equal(["success", "failed"], type.Outputs.Select(p => p.Id));
        Assert.True(type.Outputs[0].Required);
        Assert.False(type.Outputs[1].Required);
        Assert.True(NodeCatalog.ProducesDocument(NodeCatalog.ProtectPdf));
        Assert.Equal("generated", ProtectPdfStep.Mode(type.Defaults));
        Assert.Equal(12, ProtectPdfStep.Length(type.Defaults));
        Assert.Equal("protection", ProtectPdfStep.ResultName(type.Defaults));
        Assert.True(ProtectPdfStep.AllowPrint(type.Defaults));
        Assert.False(ProtectPdfStep.AllowCopy(type.Defaults));
    }

    [Fact]
    public void Helpers_default_when_settings_are_missing_and_clamp_the_length()
    {
        var empty = Json("{}");
        Assert.Equal("generated", ProtectPdfStep.Mode(empty));
        Assert.Equal(12, ProtectPdfStep.Length(empty));
        Assert.Equal("protection", ProtectPdfStep.ResultName(empty));
        Assert.Equal(8, ProtectPdfStep.Length(Json("""{ "length": 3 }""")));
        Assert.Equal(32, ProtectPdfStep.Length(Json("""{ "length": 99 }""")));
        Assert.Equal("generated", ProtectPdfStep.Mode(Json("""{ "password": "nonsense" }""")));
    }

    [Fact]
    public void Data_mode_without_a_field_is_an_error_fixed_password()
    {
        var result = Validate(Protect(new() { ["password"] = "data", ["passwordTemplate"] = "Secret123" }), ("a", "archive", ArchiveConfig()));

        var issue = Assert.Single(result.Issues, i => i.Code == "protect.fixed_password");
        Assert.Equal(GraphValidator.Error, issue.Severity);
        Assert.Equal("passwordTemplate", issue.Field);
        Assert.Equal("protect", issue.NodeId);
    }

    [Fact]
    public void Data_mode_with_a_field_is_valid() =>
        Assert.DoesNotContain(Validate(Protect(new() { ["password"] = "data", ["passwordTemplate"] = "{{customer.birthDate}}" })).Issues,
            i => i.NodeId == "protect" && i.Severity == GraphValidator.Error && i.Code != "port.unconnected");

    [Fact]
    public void Send_email_attaching_the_document_with_the_password_in_its_body_is_an_error()
    {
        var result = Validate(Protect(), ("mail", "send-email", Email("Your password {{protection.password}}", "document")));

        var issue = Assert.Single(result.Issues, i => i.Code == "protect.password_with_document");
        Assert.Equal(GraphValidator.Error, issue.Severity);
        Assert.Equal("mail", issue.NodeId);
    }

    [Fact]
    public void Second_send_email_without_attachment_carrying_the_password_is_valid()
    {
        var result = Validate(Protect(), ("m1", "send-email", Email("Your document", "document")), ("m2", "send-email", Email("Your password {{protection.password}}", "none")));

        Assert.DoesNotContain(result.Issues, i => i.Code.StartsWith("protect.", StringComparison.Ordinal));
    }

    [Fact]
    public void Custom_result_name_is_followed()
    {
        var withLock = Validate(Protect(new() { ["resultName"] = "lock" }), ("mail", "send-email", Email("{{lock.password}}", "document")));
        Assert.Contains(withLock.Issues, i => i.Code == "protect.password_with_document");

        var other = Validate(Protect(new() { ["resultName"] = "lock" }), ("mail", "send-email", Email("{{protection.password}}", "document")));
        Assert.DoesNotContain(other.Issues, i => i.Code == "protect.password_with_document");
    }

    [Fact]
    public void Password_in_write_database_is_a_warning_password_used_elsewhere()
    {
        var write = new JsonObject { ["connection"] = "db", ["sql"] = "INSERT INTO t (p) VALUES (@p)", ["parameters"] = "p = protection.password", ["maxRows"] = 1 };
        var result = Validate(Protect(), ("w", "write-database", write));

        var issue = Assert.Single(result.Issues, i => i.Code == "protect.password_used_elsewhere");
        Assert.Equal(GraphValidator.Warning, issue.Severity);
        Assert.Equal("w", issue.NodeId);
    }

    [Fact]
    public void Archive_after_protect_is_a_warning_archive_after()
    {
        var result = Validate(Protect(), ("a", "archive", ArchiveConfig()));

        var issue = Assert.Single(result.Issues, i => i.Code == "protect.archive_after");
        Assert.Equal(GraphValidator.Warning, issue.Severity);
        Assert.Equal("a", issue.NodeId);
    }

    [Fact]
    public void Archive_before_protect_is_not()
    {
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }),
            Node("a", "archive", ArchiveConfig()),
            Node("protect", "protect-pdf", Protect()));
        var edges = new JsonArray(Edge("trigger", "out", "a"), Edge("a", "out", "protect"));
        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, _) = WorkflowDefinitionParser.Parse(doc.RootElement);

        var result = GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());

        Assert.DoesNotContain(result.Issues, i => i.Code == "protect.archive_after");
    }

    [Fact]
    public void Unconnected_failed_port_message_mentions_the_password()
    {
        var result = Validate(Protect());

        var issue = Assert.Single(result.Issues, i => i.Code == "port.unconnected" && i.NodeId == "protect" && i.Port == "failed");
        Assert.Equal(GraphValidator.Warning, issue.Severity);
        Assert.Contains("password", issue.Message);
    }

    [Fact]
    public void ResolveDataPassword_missing_value_names_the_path_not_a_value()
    {
        var config = Json("""{ "passwordTemplate": "{{customer.birthDate}}{{customer.pin}}" }""");
        var (password, code, message) = ProtectPdfStep.ResolveDataPassword(config, Json("""{ "customer": { "pin": "9876" } }"""), FormatOptions.Default);

        Assert.Null(password);
        Assert.Equal("protect.password_missing", code);
        Assert.Contains("customer.birthDate", message);
        Assert.DoesNotContain("9876", message);
    }

    [Fact]
    public void ResolveDataPassword_too_short_is_password_length()
    {
        var (password, code, _) = ProtectPdfStep.ResolveDataPassword(Json("""{ "passwordTemplate": "{{pin}}" }"""), Json("""{ "pin": "123" }"""), FormatOptions.Default);

        Assert.Null(password);
        Assert.Equal("protect.password_length", code);
    }

    [Fact]
    public void ResolveDataPassword_control_character_is_password_invalid()
    {
        var (password, code, _) = ProtectPdfStep.ResolveDataPassword(Json("""{ "passwordTemplate": "{{pin}}" }"""), Json("""{ "pin": "12\u000034567" }"""), FormatOptions.Default);

        Assert.Null(password);
        Assert.Equal("protect.password_invalid", code);
    }

    [Fact]
    public void ResolveDataPassword_good_value_is_returned()
    {
        var (password, code, _) = ProtectPdfStep.ResolveDataPassword(Json("""{ "passwordTemplate": "{{a}}-{{b}}" }"""), Json("""{ "a": "1990", "b": "4321" }"""), FormatOptions.Default);

        Assert.Equal("1990-4321", password);
        Assert.Null(code);
    }
}
