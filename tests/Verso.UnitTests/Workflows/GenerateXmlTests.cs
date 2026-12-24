using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Verso.Application.Executions;

namespace Verso.UnitTests.Workflows;

/// <summary>The XML template (v:each, v:if, pieces) and the XSD check of the Generate XML step (ADR 0073).</summary>
public sealed class GenerateXmlTests
{
    private const string V = "xmlns:v=\"urn:verso:xml-template\"";

    private static readonly IReadOnlyDictionary<string, string> Reserved = MetadataFileStep.ReservedValues(
        Guid.Parse("0196a000-0000-7000-8000-000000000001"), "payments", 3, new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.Zero), null);

    private static readonly JsonElement Batch = Data("""
        { "batch": { "id": "B-1", "count": 2, "total": 150.5, "note": "" },
          "payments": [
            { "reference": "R-1", "amount": 100, "currency": "EUR", "remittance": "Invoice 7", "lines": [ { "text": "a" }, { "text": "b" } ] },
            { "reference": "R-2", "amount": 50.5, "currency": "EUR", "remittance": null, "lines": [] } ],
          "tags": [ "x", "y" ] }
        """);

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static XmlDocumentTemplate Parse(string xml)
    {
        var (template, problem) = XmlDocumentTemplate.Parse(xml);
        Assert.Null(problem);
        return template!;
    }

    private static string Render(string xml, JsonElement? data = null, bool indent = false)
    {
        var result = Parse(xml).Render(data ?? Batch, Reserved, indent);
        Assert.Empty(result.Issues);
        return new UTF8Encoding(false).GetString(result.Bytes!);
    }

    private static List<JsonElement> Issues(string xml, JsonElement? data = null)
    {
        var result = Parse(xml).Render(data ?? Batch, Reserved, indent: false);
        Assert.Null(result.Bytes);
        return [.. result.Issues.Select(i => JsonSerializer.SerializeToElement(i))];
    }

    // The template ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Each_repeats_an_element_per_item_and_the_directives_leave_no_trace()
    {
        var xml = Render($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <Batch {V} id="{"{{batch.id}}"}">
              <Pay v:each="payments" v:as="p" n="{"{{verso.position}}"}"><Ref>{"{{p.reference}}"}</Ref><Amt Ccy="{"{{p.currency}}"}">{"{{p.amount}}"}</Amt></Pay>
            </Batch>
            """);

        Assert.Equal(
            """<?xml version="1.0" encoding="utf-8"?><Batch id="B-1"><Pay n="1"><Ref>R-1</Ref><Amt Ccy="EUR">100</Amt></Pay><Pay n="2"><Ref>R-2</Ref><Amt Ccy="EUR">50.5</Amt></Pay></Batch>""",
            xml);
        Assert.DoesNotContain("urn:verso", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_counts_the_repeated_elements_and_an_empty_list_writes_none()
    {
        var template = Parse($"""<R {V}><P v:each="payments" v:as="p"><L v:each="p.lines" v:as="l">{"{{l.text}}"}-{"{{verso.position}}"}</L></P></R>""");

        var result = template.Render(Batch, Reserved, indent: false);

        Assert.Equal("""<?xml version="1.0" encoding="utf-8"?><R><P><L>a-1</L><L>b-2</L></P><P /></R>""", Encoding.UTF8.GetString(result.Bytes!));
        Assert.Equal(4, result.Repeated);
    }

    [Fact]
    public void An_item_of_plain_values_is_written_whole_and_outer_data_is_still_read()
    {
        Assert.Equal(
            """<?xml version="1.0" encoding="utf-8"?><R><Tag batch="B-1">x</Tag><Tag batch="B-1">y</Tag></R>""",
            Render($"""<R {V}><Tag v:each="tags" batch="{"{{batch.id}}"}">{"{{item}}"}</Tag></R>"""));
    }

    [Fact]
    public void If_keeps_an_element_only_when_its_value_is_filled()
    {
        var xml = Render($"""
            <R {V}>
              <P v:each="payments" v:as="p"><Ref>{"{{p.reference}}"}</Ref><Rmt v:if="p.remittance">{"{{p.remittance}}"}</Rmt><Lines v:if="p.lines">n</Lines></P>
              <Note v:if="batch.note">x</Note><Missing v:if="batch.nothing">x</Missing><Count v:if="batch.count">{"{{batch.count}}"}</Count>
            </R>
            """);

        Assert.Equal(
            """<?xml version="1.0" encoding="utf-8"?><R><P><Ref>R-1</Ref><Rmt>Invoice 7</Rmt><Lines>n</Lines></P><P><Ref>R-2</Ref></P><Count>2</Count></R>""",
            xml);
    }

    [Fact]
    public void If_with_each_is_tested_once_before_the_repetition()
    {
        Assert.Equal("""<?xml version="1.0" encoding="utf-8"?><R />""",
            Render($"""<R {V}><T v:if="batch.note" v:each="tags">{"{{item}}"}</T></R>"""));
    }

    [Fact]
    public void Values_are_encoded_so_they_never_change_the_structure()
    {
        var data = Data("""{ "a": "</x><evil attr=\"1\"/>&amp; 'q'", "b": "\" onload=\"x" }""");

        var xml = Render($"""<R {V} b="{"{{b}}"}"><x>{"{{a}}"}</x></R>""", data);

        var parsed = XDocument.Parse(xml);
        Assert.Equal("</x><evil attr=\"1\"/>&amp; 'q'", parsed.Root!.Element("x")!.Value);
        Assert.Equal("\" onload=\"x", parsed.Root.Attribute("b")!.Value);
        Assert.Single(parsed.Root.Elements());
    }

    [Fact]
    public void The_authors_namespaces_and_prefixes_are_kept()
    {
        var xml = Render($"""
            <Document xmlns="urn:iso:std:iso:20022:tech:xsd:pain.001.001.09" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" {V} xsi:schemaLocation="urn:x pain.xsd">
              <Tx v:each="payments" v:as="p"><Id>{"{{p.reference}}"}</Id></Tx>
            </Document>
            """);

        var root = XDocument.Parse(xml).Root!;
        XNamespace ns = "urn:iso:std:iso:20022:tech:xsd:pain.001.001.09";
        Assert.Equal(ns + "Document", root.Name);
        Assert.Equal(["R-1", "R-2"], root.Elements(ns + "Tx").Select(t => t.Element(ns + "Id")!.Value));
        Assert.Equal("urn:x pain.xsd", root.Attribute(XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "schemaLocation")!.Value);
        Assert.DoesNotContain("urn:verso", xml, StringComparison.Ordinal);
        Assert.StartsWith("""<?xml version="1.0" encoding="utf-8"?><Document xmlns="urn:iso""", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void Indent_lays_the_file_out_and_text_inside_an_element_is_kept()
    {
        var xml = Render($"<R {V}>\n   <A>  spaced  </A>\n<B/></R>", indent: true);

        Assert.Equal("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<R>\n  <A>  spaced  </A>\n  <B />\n</R>", xml);
    }

    [Fact]
    public void Numbers_and_reserved_values_are_written_the_same_in_any_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("el-GR");
        try
        {
            Assert.Equal(
                """<?xml version="1.0" encoding="utf-8"?><R t="150.5" at="2026-12-24T09:30:00Z" wf="payments" v="3" />""",
                Render($"""<R {V} t="{"{{batch.total}}"}" at="{"{{verso.startedAt}}"}" wf="{"{{verso.workflow}}"}" v="{"{{verso.workflowVersion}}"}"/>"""));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Comments_cdata_and_instructions_are_kept_as_typed()
    {
        Assert.Equal(
            """<?xml version="1.0" encoding="utf-8"?><R><!-- made by Verso --><![CDATA[a < b]]><?app go?></R>""",
            Render($"<R {V}><!-- made by Verso --><![CDATA[a < b]]><?app go?></R>"));
    }

    // Data faults -----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_missing_or_non_scalar_value_is_an_issue_that_names_the_path_and_never_a_value()
    {
        var issues = Issues($"""<R {V}><P v:each="payments" v:as="p"><Rmt>{"{{p.remittance}}"}</Rmt><L>{"{{p.lines}}"}</L></P></R>""");

        Assert.Equal(["xml.value_not_scalar", "xml.value_missing", "xml.value_not_scalar"], issues.Select(i => i.GetProperty("code").GetString()));
        Assert.Equal("/R/P[2]/Rmt", issues[1].GetProperty("element").GetString());
        Assert.Equal("p.remittance", issues[1].GetProperty("field").GetString());
        Assert.DoesNotContain("Invoice 7", string.Join(" ", issues.Select(i => i.GetRawText())), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nothing", "missing or null")]
    [InlineData("batch.id", "isn't a list")]
    public void Each_over_something_that_is_not_a_list_is_an_issue(string path, string words)
    {
        var issue = Assert.Single(Issues($"""<R {V}><P v:each="{path}">x</P></R>"""));

        Assert.Equal("xml.list_invalid", issue.GetProperty("code").GetString());
        Assert.Contains(words, issue.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("B-1", issue.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_character_xml_cannot_carry_is_an_issue()
    {
        var issue = Assert.Single(Issues($"""<R {V}>{"{{a}}"}</R>""", Data("{ \"a\": \"bell\\u0007\" }")));

        Assert.Equal("xml.character_invalid", issue.GetProperty("code").GetString());
    }

    [Fact]
    public void Issues_stop_after_twenty()
    {
        var many = Data("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("{}", 30)) + "] }");

        var issues = Issues($"""<R {V}><Row v:each="rows" v:as="r">{"{{r.missing}}"}</Row></R>""", many);

        Assert.Equal(21, issues.Count);
        Assert.Equal("xml.more_issues", issues[^1].GetProperty("code").GetString());
    }

    [Fact]
    public void Too_many_repeated_elements_stop_the_file()
    {
        var big = Data("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("1", XmlDocumentTemplate.MaxItems + 1)) + "] }");

        var issue = Assert.Single(Issues($"""<R {V}><Row v:each="rows"/></R>""", big));

        Assert.Equal("xml.too_many_items", issue.GetProperty("code").GetString());
    }

    [Fact]
    public void A_file_over_the_size_limit_stops_while_it_is_written()
    {
        var text = new string('x', 300_000);
        var big = Data("{ \"rows\": [" + string.Join(",", Enumerable.Repeat($"\"{text}\"", 90)) + "] }");

        var issue = Assert.Single(Issues($"""<R {V}><Row v:each="rows">{"{{item}}"}</Row></R>""", big));

        Assert.Equal("xml.too_large", issue.GetProperty("code").GetString());
    }

    // Design-time checks ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "xml.template_invalid")]
    [InlineData("<R><unclosed></R>", "xml.template_invalid")]
    [InlineData("<{{name}}/>", "xml.template_invalid")]
    [InlineData("<R {{a}}=\"1\"/>", "xml.template_invalid")]
    [InlineData("<!DOCTYPE R [<!ENTITY e \"x\">]><R>&e;</R>", "xml.dtd_not_allowed")]
    [InlineData("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><R/>", "xml.encoding_not_supported")]
    [InlineData("<R><!-- {{a}} --></R>", "xml.token_not_allowed")]
    [InlineData("<R><![CDATA[{{a}}]]></R>", "xml.token_not_allowed")]
    [InlineData("<R xmlns:p=\"{{ns}}\"/>", "xml.token_not_allowed")]
    [InlineData("<R>{{a</R>", "xml.template_invalid")]
    [InlineData("<R>a}}</R>", "xml.template_invalid")]
    [InlineData("<R>{{not a path}}</R>", "xml.template_invalid")]
    [InlineData("<R>{{verso.secret}}</R>", "xml.reserved_unknown")]
    [InlineData("<R>{{verso.position}}</R>", "xml.reserved_unknown")]
    [InlineData("<R>{{verso.document.fileName}}</R>", "xml.reserved_unknown")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\" v:each=\"rows\"/>", "xml.directive_on_root")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:repeat=\"rows\"/></R>", "xml.directive_unknown")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><v:loop/></R>", "xml.directive_unknown")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:as=\"x\"/></R>", "xml.each_invalid")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:each=\"not a path\"/></R>", "xml.each_invalid")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:each=\"rows\" v:as=\"verso\"/></R>", "xml.each_invalid")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:each=\"rows\" v:as=\"1x\"/></R>", "xml.each_invalid")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:each=\"rows\" v:as=\"r\"><B v:each=\"r.x\" v:as=\"r\"/></A></R>", "xml.each_invalid")]
    [InlineData("<R xmlns:v=\"urn:verso:xml-template\"><A v:each=\"a\" v:as=\"a1\"><B v:each=\"a1.b\" v:as=\"b1\"><C v:each=\"b1.c\" v:as=\"c1\"><D v:each=\"c1.d\"/></C></B></A></R>", "xml.each_invalid")]
    public void Templates_that_cannot_be_used_are_refused_with_a_code(string xml, string code)
    {
        var (template, problem) = XmlDocumentTemplate.Parse(xml);

        Assert.Null(template);
        Assert.Equal(code, problem!.Code);
    }

    [Fact]
    public void Three_levels_of_each_are_allowed_and_twenty_directives_at_most()
    {
        Assert.Null(XmlDocumentTemplate.Parse($"""<R {V}><A v:each="a" v:as="a1"><B v:each="a1.b" v:as="b1"><C v:each="b1.c">{"{{verso.position}}"}</C></B></A></R>""").Problem);

        var twenty = string.Concat(Enumerable.Range(1, 20).Select(i => $"<E{i} v:if=\"f\"/>"));
        Assert.Null(XmlDocumentTemplate.Parse($"<R {V}>{twenty}</R>").Problem);
        Assert.Equal("xml.each_invalid", XmlDocumentTemplate.Parse($"<R {V}>{twenty}<X v:if=\"f\"/></R>").Problem!.Code);
    }

    [Fact]
    public void A_template_over_64_kb_is_refused()
    {
        Assert.Equal("xml.template_invalid", XmlDocumentTemplate.Parse("<R>" + new string('x', GenerateXmlStep.MaxTemplateLength) + "</R>").Problem!.Code);
    }

    [Fact]
    public void The_step_check_reports_the_template_and_the_schema()
    {
        using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { xml = "<R/>", schema = "<not a schema" }));

        Assert.Equal([("schema", "xml.schema_unreadable")], GenerateXmlStep.Check(config.RootElement).Select(c => (c.Field, c.Code)));
    }

    // The schema ------------------------------------------------------------------------------------------------------

    private const string PaymentsXsd = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:test:payments" xmlns="urn:test:payments" elementFormDefault="qualified">
          <xs:element name="Payments">
            <xs:complexType><xs:sequence>
              <xs:element name="Batch" type="xs:string"/>
              <xs:element name="Payment" maxOccurs="unbounded">
                <xs:complexType><xs:sequence>
                  <xs:element name="Reference"><xs:simpleType><xs:restriction base="xs:string"><xs:maxLength value="5"/></xs:restriction></xs:simpleType></xs:element>
                  <xs:element name="Amount" type="xs:decimal"/>
                </xs:sequence></xs:complexType>
              </xs:element>
            </xs:sequence></xs:complexType>
          </xs:element>
        </xs:schema>
        """;

    private static string PaymentsXml(string reference, string amount) =>
        $"""<Payments xmlns="urn:test:payments"><Batch>B</Batch><Payment><Reference>R-1</Reference><Amount>1</Amount></Payment><Payment><Reference>{reference}</Reference><Amount>{amount}</Amount></Payment></Payments>""";

    [Fact]
    public void A_file_that_matches_the_schema_has_no_issues()
    {
        var (schema, problem) = XmlSchemaCheck.Compile(PaymentsXsd);
        Assert.Null(problem);

        Assert.Empty(XmlSchemaCheck.Validate(schema!, Encoding.UTF8.GetBytes(PaymentsXml("R-2", "2.50"))));
        Assert.Null(XmlSchemaCheck.CheckRoot(schema!, XName.Get("Payments", "urn:test:payments")));
        Assert.Equal("xml.schema_unreadable", XmlSchemaCheck.CheckRoot(schema!, XName.Get("Payments"))!.Code);
    }

    [Fact]
    public void Schema_issues_name_the_element_and_never_the_value()
    {
        var (schema, _) = XmlSchemaCheck.Compile(PaymentsXsd);

        var issues = XmlSchemaCheck.Validate(schema!, Encoding.UTF8.GetBytes(PaymentsXml("SECRET-REF", "lots"))).Select(i => JsonSerializer.SerializeToElement(i)).ToList();

        Assert.Equal(2, issues.Count);
        Assert.All(issues, i => Assert.Equal("xml.schema_invalid", i.GetProperty("code").GetString()));
        Assert.Equal(["/Payments/Payment[2]/Reference", "/Payments/Payment[2]/Amount"], issues.Select(i => i.GetProperty("element").GetString()));
        var text = string.Join(" ", issues.Select(i => i.GetRawText()));
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("lots", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_or_unexpected_element_is_reported_where_it_is()
    {
        var (schema, _) = XmlSchemaCheck.Compile(PaymentsXsd);

        var missing = XmlSchemaCheck.Validate(schema!, Encoding.UTF8.GetBytes("""<Payments xmlns="urn:test:payments"><Batch>B</Batch></Payments>"""));
        var unexpected = XmlSchemaCheck.Validate(schema!, Encoding.UTF8.GetBytes("""<Payments xmlns="urn:test:payments"><Batch>B</Batch><Other/></Payments>"""));

        Assert.Equal("/Payments", JsonSerializer.SerializeToElement(Assert.Single(missing)).GetProperty("element").GetString());
        Assert.Equal("/Payments/Other", JsonSerializer.SerializeToElement(unexpected[0]).GetProperty("element").GetString());
    }

    [Theory]
    [InlineData("<xs:include schemaLocation=\"other.xsd\"/>", "xml.schema_reference_not_allowed")]
    [InlineData("<xs:import namespace=\"urn:o\" schemaLocation=\"https://example.invalid/o.xsd\"/>", "xml.schema_reference_not_allowed")]
    [InlineData("<xs:redefine schemaLocation=\"o.xsd\"/>", "xml.schema_reference_not_allowed")]
    [InlineData("<xs:element name=\"A\" type=\"Unknown\"/>", "xml.schema_unreadable")]
    public void Schemas_that_refer_to_other_files_or_do_not_compile_are_refused(string inner, string code)
    {
        var xsd = $"""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">{inner}</xs:schema>""";

        var (schema, problem) = XmlSchemaCheck.Compile(xsd);

        Assert.Null(schema);
        Assert.Equal(code, problem!.Code);
    }

    [Fact]
    public void A_schema_with_a_dtd_is_refused()
    {
        Assert.Equal("xml.schema_unreadable", XmlSchemaCheck.Compile("<!DOCTYPE xs:schema [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]><xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"/>").Problem!.Code);
    }

    [Fact]
    public void A_template_rendered_and_checked_end_to_end()
    {
        var template = Parse($"""
            <Payments xmlns="urn:test:payments" {V}>
              <Batch>{"{{batch.id}}"}</Batch>
              <Payment v:each="payments" v:as="p"><Reference>{"{{p.reference}}"}</Reference><Amount>{"{{p.amount}}"}</Amount></Payment>
            </Payments>
            """);
        var (schema, _) = XmlSchemaCheck.Compile(PaymentsXsd);

        var rendered = template.Render(Batch, Reserved, indent: true);

        Assert.Empty(XmlSchemaCheck.Validate(schema!, rendered.Bytes!));
        Assert.Null(XmlSchemaCheck.CheckRoot(schema!, template.RootName));
    }
}
