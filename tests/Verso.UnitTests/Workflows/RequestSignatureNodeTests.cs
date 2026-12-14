using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Request e-signature node (ADR 0042): catalog entry, outputs per mode, design-time checks, the signer lines and the request key.</summary>
public sealed class RequestSignatureNodeTests
{
    private static JsonObject Config(string connection = "docusign-demo", string recipients = "{{customer.name}} <{{customer.email}}>", string subject = "Please sign {{invoice.number}}", string message = "", string anchor = "") =>
        new() { ["connection"] = connection, ["recipients"] = recipients, ["subject"] = subject, ["message"] = message, ["anchor"] = anchor, ["order"] = "sequential", ["expires"] = "7d" };

    private static WorkflowValidationDto Validate(JsonObject config, string port = "signed")
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "s", ["type"] = "request-signature", ["title"] = "Sign", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "s", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "s", ["sourcePort"] = port, ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config, string port = "signed") =>
        [.. Validate(config, port).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "s")];

    private static JsonElement Element(JsonNode o) => JsonDocument.Parse(o.ToJsonString()).RootElement;

    [Fact]
    public void Catalog_HasTheConnectionDropdown_WithNone_AndDefaultsToASimulatedStep()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.RequestSignature);
        var connection = type.ConfigSchema.GetProperty("properties").GetProperty("connection");

        Assert.Equal("signature-connection", connection.GetProperty("x-widget").GetString());
        Assert.True(connection.GetProperty("x-allow-none").GetBoolean());
        Assert.Equal(["submitted", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal("", type.Defaults.GetProperty("connection").GetString());
        Assert.False(RequestSignatureStep.IsReal(type.Defaults));
    }

    [Fact]
    public void A_real_step_has_signed_not_signed_and_failed_and_changes_the_outside_world()
    {
        Assert.Equal(["signed", "not-signed", "failed"], NodeCatalog.OutputsOf(NodeCatalog.All.Single(t => t.Type == NodeCatalog.RequestSignature), Element(Config())).Select(p => p.Id));
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.RequestSignature, Element(Config())));
        Assert.False(NodeCatalog.ChangesOutsideWorld(NodeCatalog.RequestSignature, Element(Config(connection: ""))));
    }

    [Fact]
    public void A_good_real_step_has_no_errors() => Assert.Empty(Errors(Config(message: "Hello {{customer.name}}", anchor: "/sn{n}/")));

    [Fact]
    public void A_simulated_step_saved_before_still_validates()
    {
        var saved = new JsonObject { ["conn"] = "Qualified e-signature", ["document"] = "agreement.pdf", ["signers"] = "customer@example.com", ["order"] = "sequential", ["expires"] = "7d" };
        Assert.Empty(Errors(saved, port: "submitted"));
    }

    [Theory]
    [InlineData("", "recipients")]
    [InlineData("{{customer.email", "recipients")]
    [InlineData("{{not a path}}", "recipients")]
    public void Bad_signer_lines_are_errors(string recipients, string field) =>
        Assert.Contains(Errors(Config(recipients: recipients)), i => i.Field == field);

    [Fact]
    public void Eleven_signers_are_too_many() =>
        Assert.Contains(Errors(Config(recipients: string.Join('\n', Enumerable.Range(1, 11).Select(i => $"s{i}@b.example")))), i => i.Field == "recipients");

    [Theory]
    [InlineData("/sn/")] // no {n}
    [InlineData("<script>{n}")]
    [InlineData("/a-very-long-anchor-text-here-{n}/")]
    public void An_anchor_needs_the_signer_number_and_safe_characters(string anchor) =>
        Assert.Contains(Errors(Config(anchor: anchor)), i => i.Field == "anchor");

    [Fact]
    public void A_subject_is_required() => Assert.Contains(Errors(Config(subject: " ")), i => i.Field == "subject");

    [Fact]
    public void Unconnected_not_signed_and_failed_ports_explain_where_the_run_ends()
    {
        var issues = Validate(Config()).Issues;
        Assert.Contains(issues, i => i.NodeId == "s" && i.Port == "failed" && i.Message.Contains("Rejected", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "s" && i.Port == "not-signed" && i.Message.Contains("Rejected", StringComparison.Ordinal));
    }

    [Fact]
    public void Signer_lines_are_built_from_the_data_and_empty_lines_are_left_out()
    {
        var data = Element(JsonNode.Parse("""{ "customer": { "name": "Kestrel Ltd", "email": "ap@kestrel.example", "cc": "" }, "witness": "w@x.example" }""")!);

        var (signers, issues) = RequestSignatureStep.Recipients("{{customer.name}} <{{customer.email}}>\n{{customer.cc}}\n{{witness}}", data);

        Assert.Empty(issues);
        Assert.Equal([("Kestrel Ltd", "ap@kestrel.example"), ("w@x.example", "w@x.example")], signers.Select(s => (s.Name, s.Email)));
    }

    [Fact]
    public void A_value_that_is_missing_a_list_or_not_an_address_is_an_issue_without_the_value()
    {
        var data = Element(JsonNode.Parse("""{ "name": "Kestrel Ltd", "list": [1, 2] }""")!);

        Assert.Equal("signature.value_missing", Code(RequestSignatureStep.Recipients("{{missing}}", data).Issues));
        Assert.Equal("signature.value_invalid", Code(RequestSignatureStep.Recipients("{{list}}", data).Issues));
        var invalid = RequestSignatureStep.Recipients("{{name}}", data).Issues;
        Assert.Equal("signature.recipient_invalid", Code(invalid));
        Assert.DoesNotContain("Kestrel", JsonSerializer.Serialize(invalid), StringComparison.Ordinal);
        Assert.Equal("signature.no_signers", Code(RequestSignatureStep.Recipients("{{empty}}", Element(JsonNode.Parse("""{ "empty": "" }""")!)).Issues));
    }

    [Fact]
    public void A_subject_too_long_once_filled_in_is_an_issue()
    {
        var data = Element(JsonNode.Parse($$"""{ "x": "{{new string('a', 120)}}" }""")!);
        var (text, issues) = RequestSignatureStep.Build("Sign {{x}}", data, "subject", RequestSignatureStep.MaxSubjectLength, singleLine: true);
        Assert.Null(text);
        Assert.Equal("signature.text_too_long", Code(issues));
    }

    [Theory]
    [InlineData("3d", 3)]
    [InlineData("30d", 30)]
    [InlineData("7d", 7)]
    [InlineData("other", 7)]
    public void Expiry_in_days_and_the_due_time_a_day_later(string expires, int days)
    {
        var config = Element(new JsonObject { ["expires"] = expires });
        var sent = DateTimeOffset.UnixEpoch;
        Assert.Equal(days, RequestSignatureStep.ExpireDays(config));
        Assert.Equal(sent + TimeSpan.FromDays(days + 1), RequestSignatureStep.DueAt(sent, config));
    }

    [Fact]
    public void The_request_key_is_stable_per_run_step_and_item()
    {
        var id = Guid.NewGuid();
        var key = RequestSignatureStep.RequestKey(id, "s", 0);

        Assert.Matches("^verso-[0-9a-f]{32}$", key);
        Assert.Equal(key, RequestSignatureStep.RequestKey(id, "s", 0));
        Assert.NotEqual(key, RequestSignatureStep.RequestKey(id, "s", 1));
        Assert.NotEqual(key, RequestSignatureStep.RequestKey(Guid.NewGuid(), "s", 0));
        Assert.Equal("/sn2/", RequestSignatureStep.AnchorFor("/sn{n}/", 2));
    }

    private static string? Code(IReadOnlyList<object> issues) =>
        JsonDocument.Parse(JsonSerializer.Serialize(Assert.Single(issues))).RootElement.GetProperty("code").GetString();
}
