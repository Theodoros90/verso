using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>Write metadata file in JSON, CSV and plain text (ADR 0046 addendum 1): the format setting, each format's template rules, filling in and file names.</summary>
public sealed class MetadataFileFormatTests
{
    private static readonly IReadOnlyDictionary<string, string> NoReserved = new Dictionary<string, string>();

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement Config(string json) => JsonDocument.Parse(json).RootElement;

    private static string Render(string format, string template, string data, char separator = ',')
    {
        var (bytes, issues) = MetadataFileStep.Render(format, template, separator, Data(data), NoReserved);
        Assert.True(bytes is not null, JsonSerializer.Serialize(issues));
        return Encoding.UTF8.GetString(bytes!);
    }

    private static string IssueText(string format, string template, string data, char separator = ',')
    {
        var (bytes, issues) = MetadataFileStep.Render(format, template, separator, Data(data), NoReserved);
        Assert.Null(bytes);
        return JsonSerializer.Serialize(issues);
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config)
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
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "m")];
    }

    private static JsonObject FolderConfig(string format, string field, string template, string fileName = "") =>
        new() { ["target"] = "folder", ["location"] = "dms-inbox", ["folder"] = "", ["fileName"] = fileName, ["ifExists"] = "fail", ["format"] = format, [field] = template };

    // ----- The setting -----

    [Fact]
    public void A_step_without_a_format_is_xml_and_each_format_reads_its_own_template()
    {
        Assert.Equal("xml", MetadataFileStep.Format(Config("""{ "xml": "<a/>" }""")));
        Assert.Equal("<a/>", MetadataFileStep.Template(Config("""{ "xml": "<a/>" }""")));
        Assert.Equal("[1]", MetadataFileStep.Template(Config("""{ "format": "json", "xml": "<a/>", "json": "[1]" }""")));
        Assert.Equal(';', MetadataFileStep.Separator(Config("""{ "separator": ";" }""")));
        Assert.Equal('\t', MetadataFileStep.Separator(Config("""{ "separator": "tab" }""")));
        Assert.Equal(',', MetadataFileStep.Separator(Config("{}")));
    }

    [Fact]
    public void The_catalog_offers_the_four_formats_and_every_shipped_example_is_valid()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.WriteMetadata);
        var format = type.ConfigSchema.GetProperty("properties").GetProperty("format");

        Assert.Equal(["xml", "json", "csv", "text"], format.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("xml", format.GetProperty("default").GetString());
        foreach (var f in MetadataFileStep.Formats.Keys)
        {
            Assert.Null(MetadataFileStep.ValidateTemplate(f, type.Defaults.GetProperty(f).GetString(), ','));
        }
    }

    [Fact]
    public void The_designer_checks_only_the_chosen_formats_template()
    {
        // A broken XML box is left alone while the step writes JSON.
        var config = FolderConfig("json", "json", """{ "id": "{{invoice.number}}" }""");
        config["xml"] = "<broken";
        Assert.Empty(Errors(config));

        var broken = Assert.Single(Errors(FolderConfig("json", "json", """{ "id": {{invoice.number}}x }""")));
        Assert.Equal("metadata.json_invalid", broken.Code);
        Assert.Equal("json", broken.Field);

        Assert.Empty(Errors(FolderConfig("text", "text", ""))); // an empty trigger file
        Assert.Contains(Errors(FolderConfig("csv", "csv", "")), i => i.Code == "metadata.csv_invalid" && i.Field == "csv");
    }

    [Theory]
    [InlineData("json", "{{n}}.json", null)]
    [InlineData("json", "{{n}}.xml", "The file name must end in .json.")]
    [InlineData("csv", "out.CSV", null)]
    [InlineData("csv", "out.txt", "The file name must end in .csv.")]
    [InlineData("text", "{{n}}.ok", null)]
    [InlineData("text", "{{n}}.done", null)]
    [InlineData("text", "{{n}}.ctl", null)]
    [InlineData("text", "{{n}}.exe", "The file name must end in .txt, .ctl, .dat, .ok, .done or .trg.")]
    [InlineData("xml", "{{n}}.json", "The file name must end in .xml.")]
    public void The_file_name_ends_as_the_format_allows(string format, string template, string? problem)
    {
        Assert.Equal(problem, MetadataFileStep.ValidateFileNameTemplate(template, format));

        var field = format;
        var errors = Errors(FolderConfig(format, field, format switch { "json" => "[1]", "csv" => "a", "text" => "x", _ => "<a/>" }, template));
        Assert.Equal(problem is not null, errors.Any(i => i.Field == "fileName"));
    }

    [Fact]
    public void An_empty_file_name_takes_the_documents_name_with_the_formats_ending()
    {
        Assert.Equal("INV-1.json", MetadataFileStep.ResolveFileName("", Data("{}"), "INV-1.pdf", "json").Name);
        Assert.Equal("INV-1.csv", MetadataFileStep.ResolveFileName("", Data("{}"), "INV-1.pdf", "csv").Name);
        Assert.Equal("INV-1.txt", MetadataFileStep.ResolveFileName("", Data("{}"), "INV-1.pdf", "text").Name);
        Assert.Equal("metadata.file_name_invalid", JsonDocument.Parse(JsonSerializer.Serialize(MetadataFileStep.ResolveFileName("{{n}}.xml", Data("""{ "n": "a" }"""), "x.pdf", "json").Issues)).RootElement[0].GetProperty("code").GetString());
    }

    [Fact]
    public void An_unknown_format_is_refused()
    {
        Assert.Equal("metadata.format_invalid", MetadataFileStep.ValidateTemplate("pdf", "x", ',')?.Code);
        Assert.Equal("metadata.format_invalid", Assert.Throws<StepException>(() => MetadataFileStep.Render("pdf", "x", ',', Data("{}"), NoReserved)).Code);
    }

    // ----- JSON -----

    [Theory]
    [InlineData("""{ "id": "{{invoice.number}}" }""")]
    [InlineData("""{ "id": {{invoice.number}}, "list": [ {{a}}, "x{{b}}y" ] }""")]
    [InlineData("""[ {{a}} ]""")]
    [InlineData("""{ "a": { "b": { "c": 1 } } }""")] // "}}" closing nested objects is not a piece
    [InlineData("""{ "t": "braces }} in text", "s": "\"{{a}}\"" }""")]
    [InlineData("""{ "size": {{verso.document.sizeBytes}} }""")]
    public void Json_templates_take_pieces_as_values_or_inside_strings(string template) =>
        Assert.Null(MetadataFileStep.ValidateTemplate("json", template, ','));

    [Theory]
    [InlineData("""{ {{a}}: 1 }""", "metadata.token_not_allowed")]
    [InlineData("""{ "x{{a}}": 1 }""", "metadata.token_not_allowed")]
    [InlineData("""{ "a": {{a}}1 }""", "metadata.json_invalid")]
    [InlineData("""{ "a": 1, }""", "metadata.json_invalid")]
    [InlineData("""{ "a": 1 } // note""", "metadata.json_invalid")]
    [InlineData("""{ "a": {{not a path}} }""", "metadata.json_invalid")]
    [InlineData("""{ "a": {{a }""", "metadata.json_invalid")]
    [InlineData("""{ "a": {{verso.nothing}} }""", "metadata.reserved_unknown")]
    [InlineData(""" "just text" """, "metadata.json_invalid")]
    [InlineData("""{{a}}""", "metadata.json_invalid")]
    [InlineData("  ", "metadata.json_invalid")]
    public void Json_templates_that_could_break_the_file_are_refused(string template, string code) =>
        Assert.Equal(code, MetadataFileStep.ValidateTemplate("json", template, ',')?.Code);

    [Fact]
    public void Json_values_are_written_as_json_and_strings_are_escaped()
    {
        var text = Render(
            "json",
            """{ "s": {{s}}, "in": "<{{s}}>", "n": {{n}}, "b": {{b}}, "obj": {{obj}}, "list": {{list}}, "nInString": "#{{n}}" }""",
            """{ "s": "a \"q\" \\ \n\t end", "n": 12.50, "b": false, "obj": { "x": [1, "y"] }, "list": [1, 2] }""");

        var root = JsonDocument.Parse(text).RootElement;
        Assert.Equal("a \"q\" \\ \n\t end", root.GetProperty("s").GetString());
        Assert.Equal("<a \"q\" \\ \n\t end>", root.GetProperty("in").GetString());
        Assert.Equal("12.50", root.GetProperty("n").GetRawText()); // the number exactly as in the data
        Assert.Equal(JsonValueKind.False, root.GetProperty("b").ValueKind);
        Assert.Equal("y", root.GetProperty("obj").GetProperty("x")[1].GetString());
        Assert.Equal(2, root.GetProperty("list").GetArrayLength());
        Assert.Equal("#12.50", root.GetProperty("nInString").GetString()); // the same text as XML writes for this number
    }

    [Fact]
    public void A_value_can_never_add_a_json_property()
    {
        var text = Render("json", """{ "a": "{{v}}", "b": {{v}} }""", """{ "v": "\", \"admin\": true, \"x\": \"" }""");

        var root = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["a", "b"], root.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Json_reserved_values_are_numbers_or_strings()
    {
        var reserved = MetadataFileStep.ReservedValues(Guid.Empty, "flow", 4, DateTimeOffset.UnixEpoch, ("a.pdf", 99, "ab", "application/pdf"));
        var (bytes, issues) = MetadataFileStep.Render("json", """{ "v": {{verso.workflowVersion}}, "size": {{verso.document.sizeBytes}}, "name": {{verso.document.fileName}}, "wf": "{{verso.workflow}}" }""", ',', Data("{}"), reserved);

        Assert.Empty(issues);
        Assert.Equal("""{ "v": 4, "size": 99, "name": "a.pdf", "wf": "flow" }""", Encoding.UTF8.GetString(bytes!));
    }

    [Theory]
    [InlineData("""{ "a": "{{v}}" }""", """{ "v": { "x": 1 } }""", "metadata.value_invalid")] // a group can't go inside a string
    [InlineData("""{ "a": {{v}} }""", """{ "v": null }""", "metadata.value_missing")]
    [InlineData("""{ "a": {{v}} }""", """{ }""", "metadata.value_missing")]
    [InlineData("""{ "a": {{v}} }""", """{ "v": "a\u0001b" }""", "metadata.character_invalid")]
    public void Json_values_that_cant_be_written_are_issues_without_the_value(string template, string data, string code)
    {
        var text = IssueText("json", template, data);

        Assert.Contains(code, text, StringComparison.Ordinal);
        Assert.DoesNotContain("a\\u0001b", text, StringComparison.Ordinal);
    }

    // ----- CSV -----

    [Theory]
    [InlineData("id,name\n{{invoice.number}},{{customer.name}}")]
    [InlineData("\"INV {{invoice.number}}\",x")]
    [InlineData("a,\"he said \"\"hi\"\"\",c")]
    [InlineData("{{a}}")]
    [InlineData(",{{a}},")]
    public void Csv_templates_take_whole_field_or_quoted_pieces(string template) =>
        Assert.Null(MetadataFileStep.ValidateTemplate("csv", template, ','));

    [Theory]
    [InlineData("INV {{a}},b", "metadata.token_not_allowed")]
    [InlineData("{{a}}x,b", "metadata.token_not_allowed")]
    [InlineData("\"{{a}}\"x", "metadata.csv_invalid")]
    [InlineData("a\"b", "metadata.csv_invalid")]
    [InlineData("\"open", "metadata.csv_invalid")]
    [InlineData("a,}}", "metadata.csv_invalid")]
    [InlineData("{{a", "metadata.csv_invalid")]
    [InlineData("{{verso.nothing}}", "metadata.reserved_unknown")]
    public void Csv_templates_that_could_break_a_row_are_refused(string template, string code) =>
        Assert.Equal(code, MetadataFileStep.ValidateTemplate("csv", template, ',')?.Code);

    [Fact]
    public void A_semicolon_csv_checks_whole_fields_against_its_own_separator()
    {
        Assert.Null(MetadataFileStep.ValidateTemplate("csv", "{{a}};{{b}}", ';'));
        Assert.Equal("metadata.token_not_allowed", MetadataFileStep.ValidateTemplate("csv", "{{a}},{{b}}", ';')?.Code);
    }

    [Fact]
    public void Csv_values_are_quoted_when_needed_and_rows_end_in_crlf()
    {
        var text = Render(
            "csv",
            "id,name,note,quoted\n{{id}},{{name}},{{note}},\"INV {{q}}\"\n",
            """{ "id": 7, "name": "Smith, John", "note": "line1\nline2", "q": "say \"hi\"" }""");

        Assert.Equal("id,name,note,quoted\r\n7,\"Smith, John\",\"line1\nline2\",\"INV say \"\"hi\"\"\"\r\n", text);
    }

    [Fact]
    public void A_csv_value_with_the_separator_is_quoted_for_that_separator_only()
    {
        Assert.Equal("a,b;c\r\n", Render("csv", "{{v}};c", """{ "v": "a,b" }""", ';'));
        Assert.Equal("\"a;b\";c\r\n", Render("csv", "{{v}};c", """{ "v": "a;b" }""", ';'));
        Assert.Equal("\"a\tb\"\tc\r\n", Render("csv", "{{v}}\tc", """{ "v": "a\tb" }""", '\t'));
    }

    [Fact]
    public void A_csv_value_starting_like_a_formula_is_written_as_it_is()
    {
        // Recorded in the ADR: values are not altered; the receiver is a system.
        Assert.Equal("=1+1\r\n", Render("csv", "{{v}}", """{ "v": "=1+1" }"""));
    }

    [Fact]
    public void A_csv_group_or_list_is_an_issue() =>
        Assert.Contains("metadata.value_invalid", IssueText("csv", "{{v}}", """{ "v": [1, 2] }"""), StringComparison.Ordinal);

    // ----- Plain text -----

    [Fact]
    public void Plain_text_is_written_as_typed_with_values_as_they_are()
    {
        Assert.Equal("INV-1|a & <b>|12.5\n", Render("text", "{{n}}|{{s}}|{{x}}\n", """{ "n": "INV-1", "s": "a & <b>", "x": 12.5 }"""));
    }

    [Fact]
    public void An_empty_text_template_writes_an_empty_trigger_file()
    {
        Assert.Null(MetadataFileStep.ValidateTemplate("text", "", ','));
        var (bytes, issues) = MetadataFileStep.Render("text", "", ',', Data("{}"), NoReserved);

        Assert.Empty(issues);
        Assert.Empty(bytes!);
    }

    [Theory]
    [InlineData("""{ "v": "two\nlines" }""", "metadata.character_invalid")]
    [InlineData("""{ "v": "cr\rhere" }""", "metadata.character_invalid")]
    [InlineData("""{ "v": "bell\u0007" }""", "metadata.character_invalid")]
    [InlineData("""{ "v": { "a": 1 } }""", "metadata.value_invalid")]
    [InlineData("""{ }""", "metadata.value_missing")]
    public void A_text_value_can_never_add_a_line(string data, string code) =>
        Assert.Contains(code, IssueText("text", "KEY={{v}}", data), StringComparison.Ordinal);

    [Theory]
    [InlineData("{{a", "metadata.text_invalid")]
    [InlineData("a }} b", "metadata.text_invalid")]
    [InlineData("{{bad path}}", "metadata.text_invalid")]
    [InlineData("{{verso.nothing}}", "metadata.reserved_unknown")]
    public void Text_templates_with_broken_pieces_are_refused(string template, string code) =>
        Assert.Equal(code, MetadataFileStep.ValidateTemplate("text", template, ',')?.Code);

    // ----- Shared -----

    [Theory]
    [InlineData("json", """{ "a": {{v}} }""")]
    [InlineData("csv", "{{v}}")]
    [InlineData("text", "{{v}}")]
    public void Every_format_keeps_the_size_limit(string format, string template)
    {
        var big = new string('x', MetadataFileStep.MaxFileBytes + 1);

        Assert.Contains("metadata.too_large", IssueText(format, template, $$"""{ "v": "{{big}}" }"""), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("json", """{ "a": "{{verso.document.sha256}}" }""")]
    [InlineData("csv", "{{verso.document.sha256}}")]
    [InlineData("text", "{{verso.document.sha256}}")]
    public void Every_format_needs_a_document_for_the_document_values(string format, string template)
    {
        var noDocument = MetadataFileStep.ReservedValues(Guid.NewGuid(), "k", 1, DateTimeOffset.UtcNow, null);

        Assert.Equal("metadata.no_document", Assert.Throws<StepException>(() => MetadataFileStep.Render(format, template, ',', Data("{}"), noDocument)).Code);
    }

    [Fact]
    public void Every_file_is_utf8_without_a_byte_order_mark()
    {
        var (bytes, _) = MetadataFileStep.Render("text", "{{v}}", ',', Data("""{ "v": "Ελλάδα" }"""), NoReserved);

        Assert.Equal(Encoding.UTF8.GetBytes("Ελλάδα"), bytes);
    }
}
