using System.Globalization;
using System.Text;
using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Workflows;

/// <summary>The JSON template (pieces, v:each, v:if), the data mode and the JSON Schema subset of the Generate JSON step (ADR 0074).</summary>
public sealed class GenerateJsonTests
{
    private static readonly IReadOnlyDictionary<string, string> Reserved = MetadataFileStep.ReservedValues(
        Guid.Parse("0196a000-0000-7000-8000-000000000001"), "payments", 3, new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.Zero), null);

    private static readonly JsonElement Batch = Data("""
        { "batch": { "id": "B-1", "count": 2, "total": 150.50, "note": "", "big": 123456789012345678901234567890, "flag": true, "nothing": null },
          "payments": [
            { "reference": "R-1", "amount": 100, "currency": "EUR", "remittance": "Invoice \"7\" <a&b> Ελληνικά", "lines": [ { "text": "a" }, { "text": "b" } ] },
            { "reference": "R-2", "amount": 50.5, "currency": "EUR", "remittance": null, "lines": [] } ],
          "tags": [ "x", "y" ],
          "secret": "Sensitive-Value-123" }
        """);

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonDocumentTemplate Parse(string json)
    {
        var (template, problem) = JsonDocumentTemplate.Parse(json);
        Assert.Null(problem);
        return template!;
    }

    private static string Render(string json, JsonElement? data = null, bool indent = false)
    {
        var result = Parse(json).Render(data ?? Batch, Reserved, indent);
        Assert.Empty(result.Issues);
        return new UTF8Encoding(false).GetString(result.Bytes!);
    }

    private static List<JsonElement> Issues(string json, JsonElement? data = null)
    {
        var result = Parse(json).Render(data ?? Batch, Reserved, indent: false);
        Assert.Null(result.Bytes);
        return [.. result.Issues.Select(i => JsonSerializer.SerializeToElement(i))];
    }

    private static string Problem(string json) => JsonDocumentTemplate.Parse(json).Problem!.Code;

    // The template ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Pieces_standing_as_values_are_written_as_json_and_pieces_inside_text_as_text()
    {
        var json = Render("""
            { "id": {{batch.id}}, "count": {{batch.count}}, "total": {{batch.total}}, "big": {{batch.big}}, "flag": {{batch.flag}}, "nothing": {{batch.nothing}},
              "tags": {{tags}}, "first": {{batch}}, "label": "Batch {{batch.id}} of {{batch.count}}", "version": {{verso.workflowVersion}}, "at": {{verso.startedAt}} }
            """);

        Assert.Equal(
            """{"id":"B-1","count":2,"total":150.50,"big":123456789012345678901234567890,"flag":true,"nothing":null,"tags":["x","y"],"first":{"id":"B-1","count":2,"total":150.50,"note":"","big":123456789012345678901234567890,"flag":true,"nothing":null},"label":"Batch B-1 of 2","version":3,"at":"2026-12-24T09:30:00Z"}""",
            json);
    }

    [Fact]
    public void A_value_can_never_leave_its_string()
    {
        var json = Render("""{ "a": "{{batch.id}}", "b": {{batch.id}} }""",
            Data("""{ "batch": { "id": "x\", \"injected\": true, \"y\": \"" } }"""));

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(["a", "b"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("x\", \"injected\": true, \"y\": \"", doc.RootElement.GetProperty("a").GetString());
    }

    [Fact]
    public void Text_is_written_without_html_escapes_and_line_breaks_are_escaped()
    {
        var json = Render("""{ "r": "{{remittance}}", "n": "{{note}}" }""", Data("""{ "remittance": "<a&b> Ελληνικά", "note": "line1\nline2" }"""));

        Assert.Equal("{\"r\":\"<a&b> Ελληνικά\",\"n\":\"line1\\nline2\"}", json);
    }

    [Fact]
    public void Each_repeats_the_item_for_every_element_and_keeps_fixed_elements_around_it()
    {
        var json = Render("""
            { "batch": "{{batch.id}}",
              "payments": [ "first", { "v:each": "payments", "v:as": "p", "v:item": { "n": {{verso.position}}, "ref": "{{p.reference}}", "amount": {{p.amount}}, "batch": "{{batch.id}}" } }, "last" ] }
            """);

        Assert.Equal(
            """{"batch":"B-1","payments":["first",{"n":1,"ref":"R-1","amount":100,"batch":"B-1"},{"n":2,"ref":"R-2","amount":50.5,"batch":"B-1"},"last"]}""",
            json);
    }

    [Fact]
    public void Each_without_as_names_the_item_item_and_writes_plain_items()
    {
        Assert.Equal("""{"t":["X:x","X:y"],"u":["x","y"]}""", Render("""
            { "t": [ { "v:each": "tags", "v:item": "X:{{item}}" } ], "u": [ { "v:each": "tags", "v:item": {{item}} } ] }
            """));
    }

    [Fact]
    public void Each_nests_three_deep_with_its_own_positions()
    {
        var json = Render("""
            { "p": [ { "v:each": "payments", "v:as": "p", "v:item": { "ref": "{{p.reference}}",
                "lines": [ { "v:each": "p.lines", "v:as": "l", "v:item": { "n": {{verso.position}}, "text": "{{l.text}}",
                  "tags": [ { "v:each": "tags", "v:as": "t", "v:item": "{{p.reference}}-{{l.text}}-{{t}}-{{verso.position}}" } ] } } ] } } ] }
            """);

        Assert.Equal(
            """{"p":[{"ref":"R-1","lines":[{"n":1,"text":"a","tags":["R-1-a-x-1","R-1-a-y-2"]},{"n":2,"text":"b","tags":["R-1-b-x-1","R-1-b-y-2"]}]},{"ref":"R-2","lines":[]}]}""",
            json);
    }

    [Fact]
    public void An_empty_list_writes_no_items()
    {
        Assert.Equal("""{"l":[]}""", Render("""{ "l": [ { "v:each": "empty", "v:item": 1 } ] }""", Data("""{ "empty": [] }""")));
    }

    [Fact]
    public void If_leaves_a_property_or_an_array_element_out_when_the_field_is_empty()
    {
        var json = Render("""
            { "p": [ { "v:each": "payments", "v:as": "p", "v:item": { "ref": "{{p.reference}}", "rem": { "v:if": "p.remittance", "v:value": "{{p.remittance}}" },
                "lines": { "v:if": "p.lines", "v:value": {{p.lines}} } } } ],
              "note": { "v:if": "batch.note", "v:value": "{{batch.note}}" }, "missing": { "v:if": "batch.none", "v:value": 1 }, "nothing": { "v:if": "batch.nothing", "v:value": 1 },
              "flag": { "v:if": "batch.flag", "v:value": { "v:if": "batch.count", "v:value": "both" } },
              "list": [ 1, { "v:if": "batch.note", "v:value": 2 }, { "v:if": "batch.id", "v:value": 3 } ] }
            """);

        Assert.Equal(
            """{"p":[{"ref":"R-1","rem":"Invoice \"7\" <a&b> Ελληνικά","lines":[{"text":"a"},{"text":"b"}]},{"ref":"R-2"}],"flag":"both","list":[1,3]}""",
            json);
    }

    [Fact]
    public void Indent_writes_two_spaces_and_lf_line_ends()
    {
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ]\n}", Render("""{ "a": [ 1, 2 ] }""", indent: true));
    }

    [Fact]
    public void Numbers_keep_their_own_digits_under_any_culture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("el-GR");
            Assert.Equal("""{"a":1.10,"b":"1.10","c":1E+3}""", Render("""{ "a": {{x}}, "b": "{{x}}", "c": {{y}} }""", Data("""{ "x": 1.10, "y": 1E+3 }""")));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Data_faults_are_issues_that_never_repeat_a_value()
    {
        var issues = Issues("""
            { "a": {{missing}}, "b": "{{batch}}", "c": "{{batch.nothing}}", "d": [ { "v:each": "secret", "v:item": 1 } ], "e": [ { "v:each": "nope", "v:item": 1 } ] }
            """);

        Assert.Equal(["json.value_missing", "json.value_not_scalar", "json.value_missing", "json.list_invalid", "json.list_invalid"], issues.Select(i => i.GetProperty("code").GetString()));
        Assert.Equal("$.d", issues[3].GetProperty("path").GetString());
        Assert.DoesNotContain(issues, i => i.GetRawText().Contains("Sensitive", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unpaired_surrogate_is_refused()
    {
        var issue = Assert.Single(Issues("""{ "a": "{{x}}" }""", Data("""{ "x": "a\ud800b" }""")));
        Assert.Equal("json.character_invalid", issue.GetProperty("code").GetString());
    }

    [Fact]
    public void Too_many_items_stops_the_file()
    {
        var data = Data("{ \"l\": [" + string.Join(",", Enumerable.Repeat("1", JsonDocumentTemplate.MaxItems + 1)) + "] }");

        var issue = Assert.Single(Issues("""{ "l": [ { "v:each": "l", "v:item": {{item}} } ] }""", data));

        Assert.Equal("json.too_many_items", issue.GetProperty("code").GetString());
    }

    [Fact]
    public void Too_deep_a_file_is_refused()
    {
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 60)) + "1" + new string('}', 60);
        var issue = Assert.Single(Issues("""{ "x": { "y": { "z": { "w": { "v": {{deep}} } } } } }""", Data("{ \"deep\": " + deep + " }")));

        Assert.Equal("json.too_deep", issue.GetProperty("code").GetString());
    }

    [Fact]
    public void More_than_twenty_issues_ends_with_more_issues()
    {
        var template = "{ " + string.Join(", ", Enumerable.Range(0, 25).Select(i => $"\"k{i}\": {{{{m{i}}}}}")) + " }";

        var issues = Issues(template);

        Assert.Equal(JsonDocumentTemplate.MaxIssues + 1, issues.Count);
        Assert.Equal("json.more_issues", issues[^1].GetProperty("code").GetString());
    }

    // The template, checked without data ------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "json.template_invalid")]
    [InlineData("12", "json.template_invalid")]
    [InlineData("{ \"a\": 1, }", "json.template_invalid")]
    [InlineData("{ \"a\": 1 // comment\n }", "json.template_invalid")]
    [InlineData("{ \"a\": 1, \"a\": 2 }", "json.template_invalid")]
    [InlineData("{ \"a\": {{x}", "json.template_invalid")]
    [InlineData("{ \"a\": {{not a path}} }", "json.template_invalid")]
    [InlineData("{ \"{{x}}\": 1 }", "json.token_not_allowed")]
    [InlineData("{ \"n{{x}}\": 1 }", "json.token_not_allowed")]
    [InlineData("{ \"a\": {{verso.position}} }", "json.reserved_unknown")]
    [InlineData("{ \"a\": \"{{verso.document.fileName}}\" }", "json.reserved_unknown")]
    [InlineData("{ \"a\": {{verso.nope}} }", "json.reserved_unknown")]
    [InlineData("{ \"v:each\": \"l\", \"v:item\": 1 }", "json.directive_invalid")]
    [InlineData("{ \"a\": { \"v:each\": \"l\", \"v:item\": 1 } }", "json.directive_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"l\" } ] }", "json.directive_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"l\", \"v:item\": 1, \"x\": 2 } ] }", "json.directive_invalid")]
    [InlineData("{ \"a\": { \"v:if\": \"l\" } }", "json.directive_invalid")]
    [InlineData("{ \"a\": { \"v:when\": \"l\", \"v:value\": 1 } }", "json.directive_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"l\", \"v:item\": { \"v:each\": \"m\", \"v:item\": 1 } } ] }", "json.directive_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"{{l}}\", \"v:item\": 1 } ] }", "json.each_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"l\", \"v:as\": \"verso\", \"v:item\": 1 } ] }", "json.each_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"l\", \"v:as\": \"1x\", \"v:item\": 1 } ] }", "json.each_invalid")]
    [InlineData("{ \"a\": [ { \"v:each\": \"l\", \"v:as\": \"p\", \"v:item\": [ { \"v:each\": \"m\", \"v:as\": \"p\", \"v:item\": 1 } ] } ] }", "json.each_invalid")]
    [InlineData("{ \"a\": { \"v:if\": \"verso.workflow\", \"v:value\": 1 } }", "json.each_invalid")]
    public void Templates_that_cannot_be_used_are_refused(string template, string code) => Assert.Equal(code, Problem(template));

    [Fact]
    public void Each_nests_at_most_three_deep_and_a_template_has_at_most_twenty_directives()
    {
        const string four = """
            { "a": [ { "v:each": "l", "v:as": "a", "v:item": [ { "v:each": "a.l", "v:as": "b", "v:item": [ { "v:each": "b.l", "v:as": "c", "v:item": [ { "v:each": "c.l", "v:as": "d", "v:item": 1 } ] } ] } ] } ] }
            """;
        Assert.Equal("json.each_invalid", Problem(four));

        var many = "{ " + string.Join(", ", Enumerable.Range(0, 21).Select(i => $"\"k{i}\": {{ \"v:if\": \"x\", \"v:value\": 1 }}")) + " }";
        Assert.Equal("json.each_invalid", Problem(many));
    }

    [Fact]
    public void The_reserved_marker_characters_and_an_overlong_template_are_refused()
    {
        Assert.Equal("json.template_invalid", Problem("{ \"a\": \"\uE000\" }"));
        Assert.Equal("json.template_invalid", Problem("{ \"a\": \"" + new string('x', GenerateJsonStep.MaxTemplateLength) + "\" }"));
    }

    [Fact]
    public void Text_that_looks_like_a_piece_after_an_escape_is_still_a_piece_inside_the_string()
    {
        Assert.Equal("""{"a":"\"B-1\""}""", Render("""{ "a": "\"{{batch.id}}\"" }"""));
    }

    // The data mode ---------------------------------------------------------------------------------------------------

    [Fact]
    public void The_data_mode_writes_the_data_at_a_path_as_it_is()
    {
        var all = JsonDocumentTemplate.RenderData(Batch, "", indent: false);
        using (var doc = JsonDocument.Parse(all.Bytes!))
        {
            Assert.True(JsonElement.DeepEquals(Batch, doc.RootElement));
        }

        var part = JsonDocumentTemplate.RenderData(Batch, "batch", indent: false);
        Assert.Equal("""{"id":"B-1","count":2,"total":150.50,"note":"","big":123456789012345678901234567890,"flag":true,"nothing":null}""", Encoding.UTF8.GetString(part.Bytes!));

        var missing = JsonDocumentTemplate.RenderData(Batch, "nope", indent: false);
        Assert.Null(missing.Bytes);
        Assert.Equal("json.value_missing", JsonSerializer.SerializeToElement(Assert.Single(missing.Issues)).GetProperty("code").GetString());
    }

    [Fact]
    public void Check_follows_the_mode()
    {
        using var data = JsonDocument.Parse("""{ "mode": "data", "dataPath": "not a path", "json": "" }""");
        Assert.Equal([("dataPath", "json.data_path_invalid")], GenerateJsonStep.Check(data.RootElement).Select(c => (c.Field, c.Code)));

        using var template = JsonDocument.Parse("""{ "json": "" }""");
        Assert.Equal([("json", "json.template_invalid")], GenerateJsonStep.Check(template.RootElement).Select(c => (c.Field, c.Code)));

        using var schema = JsonDocument.Parse("""{ "mode": "data", "schema": "{ \"if\": {} }" }""");
        Assert.Equal([("schema", "json.schema_keyword_unsupported")], GenerateJsonStep.Check(schema.RootElement).Select(c => (c.Field, c.Code)));
    }

    // The schema ------------------------------------------------------------------------------------------------------

    private static JsonSchemaCheck.Compiled Schema(string text)
    {
        var (schema, problem) = JsonSchemaCheck.Compile(text);
        Assert.Null(problem);
        return schema!;
    }

    private static List<JsonElement> Check(string schema, string json) =>
        [.. JsonSchemaCheck.Validate(Schema(schema), Encoding.UTF8.GetBytes(json)).Select(i => JsonSerializer.SerializeToElement(i))];

    private static void Passes(string schema, string json) => Assert.Empty(Check(schema, json));

    private static string Fails(string schema, string json) => Assert.Single(Check(schema, json)).GetProperty("keyword").GetString()!;

    [Theory]
    [InlineData("""{ "type": "string" }""", "\"a\"", "1")]
    [InlineData("""{ "type": "integer" }""", "1.0", "1.5")]
    [InlineData("""{ "type": ["string", "null"] }""", "null", "true")]
    [InlineData("""{ "enum": [1, "a", { "x": [1] }] }""", "{ \"x\": [1.0] }", "2")]
    [InlineData("""{ "const": "a" }""", "\"a\"", "\"b\"")]
    [InlineData("""{ "minItems": 2, "maxItems": 3 }""", "[1, 2]", "[1]")]
    [InlineData("""{ "maxItems": 1 }""", "[1]", "[1, 2]")]
    [InlineData("""{ "uniqueItems": true }""", "[1, \"1\", { \"a\": 1, \"b\": 2 }, { \"b\": 2, \"a\": 1.5 }]", "[{ \"a\": 1, \"b\": 2 }, { \"b\": 2, \"a\": 1.0 }]")]
    [InlineData("""{ "minLength": 2 }""", "\"😀😀\"", "\"😀\"")]
    [InlineData("""{ "maxLength": 1 }""", "\"😀\"", "\"ab\"")]
    [InlineData("""{ "pattern": "^[A-Z]{2}\\d+$" }""", "\"CY12\"", "\"cy12\"")]
    [InlineData("""{ "minimum": 0.1 }""", "0.10", "0.09")]
    [InlineData("""{ "maximum": 10 }""", "10", "10.01")]
    [InlineData("""{ "exclusiveMinimum": 0 }""", "0.001", "0")]
    [InlineData("""{ "exclusiveMaximum": 1 }""", "0.999", "1")]
    [InlineData("""{ "multipleOf": 0.01 }""", "12.34", "12.345")]
    [InlineData("""{ "format": "date" }""", "\"2026-12-24\"", "\"2026-02-30\"")]
    [InlineData("""{ "format": "date-time" }""", "\"2026-12-24T09:30:00.5+02:00\"", "\"2026-12-24 09:30\"")]
    [InlineData("""{ "format": "uuid" }""", "\"0196a000-0000-7000-8000-000000000001\"", "\"nope\"")]
    [InlineData("""{ "not": { "type": "string" } }""", "1", "\"a\"")]
    [InlineData("""{ "anyOf": [ { "type": "string" }, { "type": "number" } ] }""", "1", "true")]
    [InlineData("""{ "oneOf": [ { "type": "number" }, { "type": "integer" } ] }""", "1.5", "1")]
    [InlineData("""{ "additionalProperties": false, "properties": { "a": true } }""", "{ \"a\": 1 }", "{ \"a\": 1, \"b\": 2 }")]
    [InlineData("""{ "required": ["a"] }""", "{ \"a\": null }", "{ \"b\": 1 }")]
    [InlineData("""{ "$defs": { "n": { "type": "number" } }, "$ref": "#/$defs/n" }""", "1", "\"a\"")]
    [InlineData("""{ "items": false }""", "[]", "[1]")]
    public void Every_keyword_of_the_subset_is_checked(string schema, string passes, string fails)
    {
        Passes(schema, passes);
        Assert.NotEmpty(Check(schema, fails));
    }

    [Fact]
    public void Rules_that_do_not_apply_to_a_kind_of_value_pass_it()
    {
        Passes("""{ "minLength": 5, "minimum": 5, "minItems": 5, "required": ["x"], "format": "date", "pattern": "^x$" }""", "true");
        Passes("""{ "format": "email" }""", "\"not checked\"");
    }

    [Fact]
    public void Issues_name_the_path_keyword_and_schema_path_but_never_a_value()
    {
        const string schema = """
            { "type": "object", "required": ["batch", "payments"],
              "properties": {
                "payments": { "type": "array", "items": { "$ref": "#/$defs/payment" } } },
              "$defs": { "payment": { "type": "object", "additionalProperties": false, "required": ["ref"],
                "properties": { "ref": { "type": "string", "enum": ["Sensitive-OK"] }, "amount": { "type": "number", "minimum": 0 } } } } }
            """;

        var issues = Check(schema, """{ "payments": [ { "ref": "Sensitive-Value-123", "amount": -1 }, { "amount": 1, "extra": "Sensitive-Value-456" } ] }""");

        Assert.Equal(
            [("$", "required"), ("$.payments[0].ref", "enum"), ("$.payments[0].amount", "minimum"), ("$.payments[1].extra", "additionalProperties"), ("$.payments[1]", "required")],
            issues.Select(i => (i.GetProperty("path").GetString(), i.GetProperty("keyword").GetString())));
        Assert.Equal("#/$defs/payment/properties/amount/minimum", issues[2].GetProperty("schemaPath").GetString());
        Assert.DoesNotContain(issues, i => i.GetRawText().Contains("Sensitive", StringComparison.Ordinal));
        Assert.All(issues, i => Assert.Equal("json.schema_invalid", i.GetProperty("code").GetString()));
    }

    [Fact]
    public void Allof_reports_every_failing_rule_and_the_list_is_capped()
    {
        Assert.Equal(2, Check("""{ "allOf": [ { "type": "string" }, { "minimum": 5 } ] }""", "1").Count);

        var issues = Check("""{ "items": { "type": "string" } }""", "[" + string.Join(",", Enumerable.Repeat("1", 30)) + "]");
        Assert.Equal(JsonDocumentTemplate.MaxIssues + 1, issues.Count);
        Assert.Equal("json.more_issues", issues[^1].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("""{ "if": { "type": "string" }, "then": {} }""", "json.schema_keyword_unsupported")]
    [InlineData("""{ "patternProperties": {} }""", "json.schema_keyword_unsupported")]
    [InlineData("""{ "items": [ { "type": "string" } ] }""", "json.schema_keyword_unsupported")]
    [InlineData("""{ "properties": { "a": { "$defs": {} } } }""", "json.schema_keyword_unsupported")]
    [InlineData("""{ "$ref": "https://example.test/schema.json" }""", "json.schema_reference_not_allowed")]
    [InlineData("""{ "$ref": "other.json#/$defs/a" }""", "json.schema_reference_not_allowed")]
    [InlineData("""{ "$ref": "#/properties/a" }""", "json.schema_reference_not_allowed")]
    [InlineData("""{ "$ref": "#/$defs/none" }""", "json.schema_unreadable")]
    [InlineData("""{ "$defs": { "a": { "$ref": "#/$defs/b" }, "b": { "anyOf": [ { "$ref": "#/$defs/a" } ] } } }""", "json.schema_unreadable")]
    [InlineData("""{ "type": "text" }""", "json.schema_unreadable")]
    [InlineData("""{ "minLength": -1 }""", "json.schema_unreadable")]
    [InlineData("""{ "multipleOf": 0 }""", "json.schema_unreadable")]
    [InlineData("""{ "pattern": "([" }""", "json.schema_unreadable")]
    [InlineData("""{ "anyOf": [] }""", "json.schema_unreadable")]
    [InlineData("[1]", "json.schema_unreadable")]
    [InlineData("{ nope", "json.schema_unreadable")]
    public void Schemas_outside_the_subset_are_refused(string schema, string code) =>
        Assert.Equal(code, JsonSchemaCheck.Compile(schema).Problem!.Code);

    [Fact]
    public void A_recursive_schema_that_goes_into_a_value_is_allowed()
    {
        const string tree = """
            { "$ref": "#/$defs/node", "$defs": { "node": { "type": "object", "properties": { "children": { "type": "array", "items": { "$ref": "#/$defs/node" } } } } } }
            """;

        Passes(tree, """{ "children": [ { "children": [] }, {} ] }""");
        Assert.Equal("type", Fails(tree, """{ "children": [ 1 ] }"""));
    }

    [Fact]
    public void Annotations_are_ignored()
    {
        Passes("""{ "$schema": "https://json-schema.org/draft/2020-12/schema", "$id": "urn:x", "title": "T", "description": "D", "default": 1, "examples": [], "$comment": "c", "deprecated": false, "readOnly": true, "writeOnly": false }""", "1");
    }

    [Fact]
    public void A_slow_pattern_stops_the_check()
    {
        var schema = Schema("""{ "pattern": "^(a+)+$" }""");
        var value = Encoding.UTF8.GetBytes("\"" + new string('a', 40) + "!\"");

        var error = Assert.Throws<StepException>(() => JsonSchemaCheck.Validate(schema, value));

        Assert.Equal("json.schema_timeout", error.Code);
        Assert.False(error.Retryable);
    }
}
