using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Write metadata file step (ADR 0046): catalog entry, design-time checks, the XML template rules, filling it in, and the file-name and sub-folder rules.</summary>
public sealed class MetadataFileStepTests
{
    private const string GoodXml = """<?xml version="1.0" encoding="UTF-8"?><doc><id>{{invoice.number}}</id><a b="{{customer.name}}"/></doc>""";

    private static JsonObject SftpConfig(string xml = GoodXml, string fileName = "{{invoice.number}}.xml", string folder = "/in") =>
        new() { ["target"] = "sftp", ["connection"] = "partner-sftp", ["location"] = "", ["folder"] = folder, ["fileName"] = fileName, ["ifExists"] = "fail", ["xml"] = xml };

    private static JsonObject FolderConfig(string location = "dms-inbox", string folder = "invoices", string xml = GoodXml) =>
        new() { ["target"] = "folder", ["connection"] = "", ["location"] = location, ["folder"] = folder, ["fileName"] = "", ["ifExists"] = "fail", ["xml"] = xml };

    private static WorkflowValidationDto Validate(JsonObject config)
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "m", ["type"] = "write-metadata", ["title"] = "Metadata", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "m", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "m", ["sourcePort"] = "written", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config) =>
        [.. Validate(config).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "m")];

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement;

    private static readonly IReadOnlyDictionary<string, string> NoReserved = new Dictionary<string, string>();

    [Fact]
    public void Catalog_HasTargetsAndTwoOutputs_AndAlwaysChangesTheOutsideWorld()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.WriteMetadata);

        Assert.Equal("output", type.Category);
        Assert.Equal(["written", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal(["target"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString())); // the template is checked per format (addendum 1)
        Assert.Equal("sftp-connection", type.ConfigSchema.GetProperty("properties").GetProperty("connection").GetProperty("x-widget").GetString());
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.WriteMetadata, type.Defaults));
        Assert.Null(MetadataFileStep.ValidateTemplate(type.Defaults.GetProperty("xml").GetString())); // the shipped example is itself valid
    }

    [Fact]
    public void A_valid_step_has_no_errors_on_either_target()
    {
        Assert.Empty(Errors(SftpConfig()));
        Assert.Empty(Errors(FolderConfig()));
    }

    [Theory]
    [InlineData("""<a>{{invoice.number</a>""", "metadata.xml_invalid")]
    [InlineData("""<a>}}</a>""", "metadata.xml_invalid")]
    [InlineData("""<a>{{not a path}}</a>""", "metadata.xml_invalid")]
    [InlineData("""<a>{{verso.nothing}}</a>""", "metadata.reserved_unknown")]
    [InlineData("""<a><b></a>""", "metadata.xml_invalid")]
    [InlineData("""text only""", "metadata.xml_invalid")]
    [InlineData("""<{{invoice.number}}>x</{{invoice.number}}>""", "metadata.token_not_allowed")]
    [InlineData("""<a {{invoice.number}}="1"/>""", "metadata.token_not_allowed")]
    [InlineData("""<a><!-- {{invoice.number}} --></a>""", "metadata.token_not_allowed")]
    [InlineData("""<a><![CDATA[{{invoice.number}}]]></a>""", "metadata.token_not_allowed")]
    [InlineData("""<a><?pi {{invoice.number}}?></a>""", "metadata.token_not_allowed")]
    [InlineData("""<!DOCTYPE a [<!ENTITY x "y">]><a>&x;</a>""", "metadata.dtd_not_allowed")]
    [InlineData("""<?xml version="1.0" encoding="ISO-8859-1"?><a/>""", "metadata.encoding_not_supported")]
    public void The_template_rules_catch_what_could_break_the_file(string xml, string code)
    {
        Assert.Equal(code, MetadataFileStep.ValidateTemplate(xml)?.Code);

        var issue = Assert.Single(Errors(SftpConfig(xml)), i => i.Field == "xml");
        Assert.Equal(code, issue.Code);
    }

    [Theory]
    [InlineData("""<a>{{invoice.number}}</a>""")]
    [InlineData("""<a b="{{customer.name}}">{{verso.document.sha256}} {{ verso.startedAt }}</a>""")]
    [InlineData("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<ns:a xmlns:ns=\"urn:x\"><ns:b>{{totals.gross}}</ns:b></ns:a>")]
    public void The_template_rules_accept_pieces_in_text_and_attribute_values(string xml) =>
        Assert.Null(MetadataFileStep.ValidateTemplate(xml));

    [Fact]
    public void A_template_that_is_too_long_or_empty_is_refused()
    {
        Assert.Equal("metadata.xml_invalid", MetadataFileStep.ValidateTemplate("   ")?.Code);
        Assert.Equal("metadata.xml_invalid", MetadataFileStep.ValidateTemplate("<a>" + new string('x', MetadataFileStep.MaxXmlTemplateLength) + "</a>")?.Code);
    }

    [Fact]
    public void Filling_in_encodes_every_value_and_keeps_the_xml_well_formed()
    {
        var (bytes, issues) = MetadataFileStep.Render(
            """<a b="{{v}}">{{v}}</a>""",
            Data("""{ "v": "x & <y> \"q\" 'z'\r\n\tend" }"""), NoReserved);

        Assert.Empty(issues);
        var root = XDocument.Parse(Encoding.UTF8.GetString(bytes!)).Root!;
        Assert.Equal("x & <y> \"q\" 'z'\r\n\tend", root.Value);
        Assert.Equal(root.Value, root.Attribute("b")!.Value); // an attribute keeps its line breaks too
    }

    [Fact]
    public void Numbers_and_booleans_are_written_with_the_invariant_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("el-GR");
        try
        {
            var (bytes, _) = MetadataFileStep.Render("<a>{{n}}|{{b}}|{{big}}</a>", Data("""{ "n": 1234.5, "b": true, "big": 12345678901 }"""), NoReserved);

            Assert.Equal("<a>1234.5|true|12345678901</a>", Encoding.UTF8.GetString(bytes!));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Reserved_values_are_filled_in_and_the_document_ones_need_a_document()
    {
        var reserved = MetadataFileStep.ReservedValues(Guid.Parse("11111111-2222-3333-4444-555555555555"), "invoice-flow", 3, new DateTimeOffset(2026, 12, 14, 8, 30, 15, TimeSpan.FromHours(2)), ("a.pdf", 123, new string('a', 64), "application/pdf"));
        var (bytes, issues) = MetadataFileStep.Render(
            "<a w=\"{{verso.workflow}}\" v=\"{{verso.workflowVersion}}\" t=\"{{verso.startedAt}}\" f=\"{{verso.document.fileName}}\" s=\"{{verso.document.sizeBytes}}\" c=\"{{verso.document.contentType}}\" e=\"{{verso.executionId}}\"/>",
            Data("{}"), reserved);

        Assert.Empty(issues);
        Assert.Equal(
            "<a w=\"invoice-flow\" v=\"3\" t=\"2026-12-14T06:30:15Z\" f=\"a.pdf\" s=\"123\" c=\"application/pdf\" e=\"11111111-2222-3333-4444-555555555555\"/>",
            Encoding.UTF8.GetString(bytes!));

        var noDocument = MetadataFileStep.ReservedValues(Guid.NewGuid(), "k", 1, DateTimeOffset.UtcNow, null);
        var ex = Assert.Throws<StepException>(() => MetadataFileStep.Render("<a>{{verso.document.sha256}}</a>", Data("{}"), noDocument));
        Assert.Equal("metadata.no_document", ex.Code);
        Assert.False(ex.Retryable);
    }

    [Theory]
    [InlineData("""{ "v": null }""", "metadata.value_missing")]
    [InlineData("""{ }""", "metadata.value_missing")]
    [InlineData("""{ "v": [1] }""", "metadata.value_invalid")]
    [InlineData("""{ "v": { "x": 1 } }""", "metadata.value_invalid")]
    [InlineData("""{ "v": "a\u0001b" }""", "metadata.character_invalid")]
    [InlineData("""{ "v": "a￾b" }""", "metadata.character_invalid")]
    public void A_value_that_cant_be_written_is_an_issue_that_never_holds_the_value(string data, string code)
    {
        var (bytes, issues) = MetadataFileStep.Render("<a>{{v}}</a>", Data(data), NoReserved);

        Assert.Null(bytes);
        var text = JsonSerializer.Serialize(issues);
        Assert.Contains(code, text, StringComparison.Ordinal);
        Assert.DoesNotContain("a\\u0001b", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_surrogate_pair_is_a_valid_character_and_a_lone_surrogate_is_not()
    {
        var (bytes, issues) = MetadataFileStep.Render("<a>{{v}}</a>", Data("""{ "v": "grin 😀" }"""), NoReserved);
        Assert.Empty(issues);
        Assert.Contains("😀", Encoding.UTF8.GetString(bytes!), StringComparison.Ordinal);

        Assert.True(MetadataFileStep.HasInvalidXmlCharacter("lone \uD83D here"));
    }

    [Fact]
    public void The_finished_file_may_not_pass_the_size_limit()
    {
        var big = new string('x', MetadataFileStep.MaxFileBytes);
        var (bytes, issues) = MetadataFileStep.Render("<a>{{v}}</a>", Data($$"""{ "v": "{{big}}" }"""), NoReserved);

        Assert.Null(bytes);
        Assert.Contains("metadata.too_large", JsonSerializer.Serialize(issues), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("invoices", true)]
    [InlineData("invoices/2026", true)]
    [InlineData("a b/c-d_e.f", true)]
    [InlineData("..", false)]
    [InlineData("a/../b", false)]
    [InlineData("/abs", false)]
    [InlineData("a//b", false)]
    [InlineData("a/", false)]
    [InlineData(".hidden", false)]
    [InlineData("~tmp", false)]
    [InlineData("a\\b", false)]
    [InlineData("C:", false)]
    [InlineData("name.", false)]
    public void Sub_folders_are_plain_relative_names(string subFolder, bool valid) =>
        Assert.Equal(valid, MetadataFileStep.IsValidSubFolder(subFolder));

    [Theory]
    [InlineData("", null)]
    [InlineData("{{invoice.number}}.xml", null)]
    [InlineData("meta.XML", null)]
    [InlineData("{{invoice.number}}.pdf", "The file name must end in .xml.")]
    [InlineData("meta", "The file name must end in .xml.")]
    public void File_name_templates_must_end_in_xml(string template, string? problem) =>
        Assert.Equal(problem, MetadataFileStep.ValidateFileNameTemplate(template));

    [Fact]
    public void An_empty_file_name_takes_the_documents_name_and_a_wrong_extension_is_an_issue()
    {
        var (name, issues) = MetadataFileStep.ResolveFileName("", Data("{}"), "INV-1.pdf");
        Assert.Equal("INV-1.xml", name);
        Assert.Empty(issues);

        Assert.Equal("metadata.no_document", Assert.Throws<StepException>(() => MetadataFileStep.ResolveFileName("", Data("{}"), null)).Code);

        var (wrong, wrongIssues) = MetadataFileStep.ResolveFileName("{{n}}.txt", Data("""{ "n": "a" }"""), "x.pdf");
        Assert.Null(wrong);
        Assert.Contains("metadata.file_name_invalid", JsonSerializer.Serialize(wrongIssues), StringComparison.Ordinal);

        var (_, missing) = MetadataFileStep.ResolveFileName("{{n}}.xml", Data("{}"), "x.pdf");
        Assert.Contains("metadata.value_missing", JsonSerializer.Serialize(missing), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "target": "", "xml": "<a/>" }""", "target")]
    [InlineData("""{ "target": "sftp", "connection": "", "folder": "/in", "xml": "<a/>" }""", "connection")]
    [InlineData("""{ "target": "sftp", "connection": "partner-sftp", "folder": "in", "xml": "<a/>" }""", "folder")]
    [InlineData("""{ "target": "sftp", "connection": "partner-sftp", "folder": "/in/../x", "xml": "<a/>" }""", "folder")]
    [InlineData("""{ "target": "folder", "location": "", "folder": "", "xml": "<a/>" }""", "location")]
    [InlineData("""{ "target": "folder", "location": "Bad Key", "folder": "", "xml": "<a/>" }""", "location")]
    [InlineData("""{ "target": "folder", "location": "dms-inbox", "folder": "../up", "xml": "<a/>" }""", "folder")]
    [InlineData("""{ "target": "folder", "location": "dms-inbox", "folder": "", "fileName": "x.pdf", "xml": "<a/>" }""", "fileName")]
    public void The_designer_flags_a_target_or_name_that_cant_work(string json, string field)
    {
        var config = JsonNode.Parse(json)!.AsObject();

        Assert.Contains(Errors(config), i => i.Field == field);
    }

    [Fact]
    public void A_failed_output_carries_the_rejection_warning()
    {
        var warnings = Validate(SftpConfig()).Issues.Where(i => i.NodeId == "m").ToList();

        Assert.Contains(warnings, i => i.Message.Contains("will end the run as Rejected", StringComparison.Ordinal));
    }
}
