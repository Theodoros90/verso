using System.Text;
using System.Text.Json;
using Verso.Application.Executions;
using Verso.Rendering.Binding;

namespace Verso.UnitTests.Workflows;

/// <summary>The text template and the settings of the Generate text step (ADR 0076).</summary>
public sealed class GenerateTextTests
{
    private static readonly JsonElement Data = Parse("""
        { "batch": { "id": "B-17", "date": "2026-12-24", "note": "" },
          "payments": [
            { "reference": "PAY-1", "name": "Kestrel Ltd", "amount": 150.5, "lines": [ { "text": "a" }, { "text": "b" } ] },
            { "reference": "PAY-2", "name": "Ωmega Ναυτιλιακή", "amount": -12.25, "lines": [] } ],
          "secret": "Sensitive-Value-123", "multi": "one\ntwo", "group": { "a": 1 } }
        """);

    private static readonly IReadOnlyDictionary<string, string> Reserved = new Dictionary<string, string>
    {
        ["verso.executionId"] = "6f1c0000-0000-0000-0000-000000000001", ["verso.workflow"] = "payments", ["verso.workflowVersion"] = "3",
        ["verso.startedAt"] = "2026-12-24T09:30:00Z",
    };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static TextDocumentTemplate Template(string text)
    {
        var (template, problem) = TextDocumentTemplate.Parse(text);
        Assert.True(template is not null, problem?.Message);
        return template!;
    }

    private static TextDocumentTemplate.Options Options(string lineEnd = "\n", int? recordLength = null, string encoding = "utf-8", bool cut = false) =>
        new(lineEnd, recordLength, GenerateTextStep.EncodingFor(encoding)!, encoding == "utf-8-bom", cut, FormatOptions.Default);

    private static TextDocumentTemplate.Rendered Render(string text, TextDocumentTemplate.Options? options = null, JsonElement? data = null) =>
        Template(text).Render(data ?? Data, Reserved, options ?? Options());

    private static string Text(string text, TextDocumentTemplate.Options? options = null, JsonElement? data = null)
    {
        var result = Render(text, options, data);
        Assert.True(result.Bytes is not null, string.Join(" | ", result.Issues.Select(i => JsonSerializer.Serialize(i))));
        return Encoding.UTF8.GetString(result.Bytes!);
    }

    private static List<JsonElement> Issues(string text, TextDocumentTemplate.Options? options = null, JsonElement? data = null)
    {
        var result = Render(text, options, data);
        Assert.Null(result.Bytes);
        return [.. result.Issues.Select(i => JsonSerializer.SerializeToElement(i))];
    }

    private static string Code(string text) => TextDocumentTemplate.Parse(text).Problem!.Code;

    [Fact]
    public void Writes_lines_as_typed_with_values_filled_in()
    {
        Assert.Equal("Batch B-17 of 2026-12-24\n  indented, kept\n", Text("Batch {{batch.id}} of {{batch.date}}\n  indented, kept\n"));
    }

    [Fact]
    public void Each_repeats_its_lines_and_never_writes_the_block_lines()
    {
        Assert.Equal(
            "HEAD\n1 PAY-1\n- a\n- b\n2 PAY-2\nEND 2\n",
            Text("HEAD\n{{#each payments as p}}\n{{verso.position}} {{p.reference}}\n  {{#each p.lines as l}}\n- {{l.text}}\n  {{/each}}\n{{/each}}\nEND {{payments | count}}"));
    }

    [Fact]
    public void An_item_without_a_name_is_called_item_and_the_run_data_stays_reachable()
    {
        Assert.Equal("B-17/PAY-1\nB-17/PAY-2\n", Text("{{#each payments}}\n{{batch.id}}/{{item.reference}}\n{{/each}}"));
    }

    [Fact]
    public void If_writes_its_lines_only_when_the_value_is_filled()
    {
        const string template = "{{#if batch.note}}\nNote: {{batch.note}}\n{{else}}\nNo note\n{{/if}}\n{{#if batch.id}}\nId\n{{/if}}\n{{#if missing.path}}\nNever\n{{/if}}";
        Assert.Equal("No note\nId\n", Text(template));
        Assert.Equal("1\n", Text("{{#each payments as p}}\n{{#if p.lines}}\n{{verso.position}}\n{{/if}}\n{{/each}}"));
    }

    [Theory]
    [InlineData("{{p.reference | left:8}}|", "PAY-1   |")]
    [InlineData("{{p.reference | right:8}}|", "   PAY-1|")]
    [InlineData("{{p.reference | center:8}}|", " PAY-1  |")]
    [InlineData("{{p.amount | decimals:2}}", "150.50")]
    [InlineData("{{p.amount | implied:2 | zeros:8}}", "00015050")]
    [InlineData("{{p.amount | decimals:2 | right:9}}", "   150.50")]
    [InlineData("{{verso.position | zeros:4}}", "0001")]
    public void Fixed_width_filters_place_the_first_item(string piece, string expected)
    {
        var text = Text("{{#each payments as p}}\n{{#if p.lines}}\n" + piece + "\n{{/if}}\n{{/each}}");
        Assert.Equal(expected + "\n", text);
    }

    [Fact]
    public void A_negative_number_keeps_its_sign_in_front_of_the_zeros()
    {
        Assert.Equal("00015050\n-0001225\n", Text("{{#each payments as p}}\n{{p.amount | implied:2 | zeros:8}}\n{{/each}}"));
    }

    [Fact]
    public void Decimals_and_implied_never_round()
    {
        var issue = Assert.Single(Issues("{{payments | sum:amount | decimals:1}}"));
        Assert.Equal("text.value_invalid", issue.GetProperty("code").GetString());
        Assert.Contains("round", issue.GetProperty("message").GetString());
        Assert.Single(Issues("{{payments | sum:amount | implied:1}}"));
        Assert.Equal("138.25 13825\n", Text("{{payments | sum:amount}} {{payments | sum:amount | implied:2}}"));
    }

    [Fact]
    public void Count_and_sum_total_a_list()
    {
        Assert.Equal("2 138.25\n", Text("{{payments | count}} {{payments | sum:amount | decimals:2}}"));
        Assert.Equal("text.value_invalid", Assert.Single(Issues("{{batch.id | count}}")).GetProperty("code").GetString());
        var issue = Assert.Single(Issues("{{payments | sum:reference}}"));
        Assert.Contains("item 1", issue.GetProperty("message").GetString());
    }

    [Fact]
    public void Numbers_are_never_cut_and_text_is_cut_only_when_asked()
    {
        var numbers = Issues("{{#each payments as p}}\n{{p.amount | decimals:2 | right:3}}\n{{/each}}");
        Assert.Equal(2, numbers.Count);
        Assert.All(numbers, i => Assert.Equal("text.value_too_long", i.GetProperty("code").GetString()));

        var text = Assert.Single(Issues("{{#each payments as p}}\n{{p.name | left:12}}\n{{/each}}"));
        Assert.Equal("text.value_too_long", text.GetProperty("code").GetString());
        Assert.Equal([2], text.GetProperty("items").EnumerateArray().Select(i => i.GetInt32()));

        Assert.Equal("Kestrel Ltd \nΩmega Ναυτιλ\n", Text("{{#each payments as p}}\n{{p.name | left:12}}\n{{/each}}", Options(cut: true)));
        Assert.Equal(2, Issues("{{#each payments as p}}\n{{p.amount | decimals:2 | right:3}}\n{{/each}}", Options(cut: true)).Count);
    }

    [Fact]
    public void Zeros_never_pads_text()
    {
        Assert.Equal("text.value_invalid", Assert.Single(Issues("{{batch.id | zeros:6}}")).GetProperty("code").GetString());
        Assert.Equal("text.value_too_long", Assert.Single(Issues("{{payments | count | zeros:1}}{{payments | sum:amount | implied:2 | zeros:3}}")).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("yyyymmdd", "20261224")]
    [InlineData("ddmmyy", "241226")]
    [InlineData("dd/mm/yyyy", "24/12/2026")]
    [InlineData("dd.mm.yyyy", "24.12.2026")]
    public void Date_forms_write_a_date_in_fixed_digits(string form, string expected)
    {
        Assert.Equal(expected + "\n", Text("{{batch.date | date:" + form + "}}"));
    }

    [Fact]
    public void The_designer_filters_use_the_format_set()
    {
        Assert.Equal("24 Dec 2026 B-17 €138.25\n", Text("{{batch.date | date}} {{batch.id | upper}} {{payments | sum:amount | money}}"));
        Assert.Equal("24 Dec 2026 b-17\n", Text("{{batch.date | date}} {{batch.id | lower}}"));
    }

    [Fact]
    public void Line_ends_and_record_length_shape_the_records()
    {
        const string template = "{{#each payments as p}}\n{{p.reference | left:6}}{{p.amount | implied:2 | zeros:6}}\n{{/each}}";
        Assert.Equal("PAY-1 015050\r\nPAY-2 -01225\r\n", Text(template, Options("\r\n", 12)));
        Assert.Equal("PAY-1 015050PAY-2 -01225", Text(template, Options("", 12)));
        var issue = Issues(template, Options("\n", 13));
        Assert.Equal(2, issue.Count);
        Assert.All(issue, i => Assert.Equal("text.record_length", i.GetProperty("code").GetString()));
    }

    [Fact]
    public void Encodings_write_their_own_bytes_and_refuse_what_they_cannot_hold()
    {
        var bom = Render("{{batch.id}}", Options(encoding: "utf-8-bom")).Bytes!;
        Assert.Equal([0xEF, 0xBB, 0xBF, (byte)'B'], bom[..4]);

        var greek = Render("{{#each payments as p}}\n{{p.name}}\n{{/each}}", Options(encoding: "windows-1253")).Bytes!;
        Assert.Equal("Kestrel Ltd\nΩmega Ναυτιλιακή\n", GenerateTextStep.EncodingFor("windows-1253")!.GetString(greek));

        var ebcdic = Render("{{batch.id}}", Options(encoding: "ibm037")).Bytes!;
        Assert.Equal([0xC2, 0x60, 0xF1, 0xF7, 0x25], ebcdic);

        var issue = Assert.Single(Issues("{{#each payments as p}}\n{{p.name}}\n{{/each}}", Options(encoding: "iso-8859-1")));
        Assert.Equal("text.character_invalid", issue.GetProperty("code").GetString());
        Assert.Equal(2, issue.GetProperty("line").GetInt32());
    }

    [Fact]
    public void A_value_cannot_add_a_line_or_be_a_group()
    {
        Assert.Equal("text.character_invalid", Assert.Single(Issues("{{multi}}")).GetProperty("code").GetString());
        Assert.Equal("text.value_not_scalar", Assert.Single(Issues("{{group}}")).GetProperty("code").GetString());
        Assert.Equal("text.value_not_scalar", Assert.Single(Issues("{{payments}}")).GetProperty("code").GetString());
        Assert.Equal("text.value_missing", Assert.Single(Issues("{{nothing.here}}")).GetProperty("code").GetString());
        Assert.Equal("text.list_invalid", Assert.Single(Issues("{{#each batch as b}}\nx\n{{/each}}")).GetProperty("code").GetString());
    }

    [Fact]
    public void Verso_fills_in_its_own_values()
    {
        Assert.Equal("payments v0003 2026-12-24T09:30:00Z\n", Text("{{verso.workflow}} v{{verso.workflowVersion | zeros:4}} {{verso.startedAt}}"));
    }

    [Theory]
    [InlineData("", "text.template_invalid")]
    [InlineData("a {{b", "text.template_invalid")]
    [InlineData("{{#each payments}}\nx", "text.block_invalid")]
    [InlineData("x\n{{/each}}", "text.block_invalid")]
    [InlineData("x {{#if a}}", "text.block_invalid")]
    [InlineData("{{else}}", "text.block_invalid")]
    [InlineData("{{#each a as verso}}\nx\n{{/each}}", "text.block_invalid")]
    [InlineData("{{#each a as p}}\n{{#each b as p}}\n{{/each}}\n{{/each}}", "text.block_invalid")]
    [InlineData("{{#each a as p}}\n{{#each b as q}}\n{{#each c as r}}\n{{#each d as s}}\n{{/each}}\n{{/each}}\n{{/each}}\n{{/each}}", "text.block_invalid")]
    [InlineData("{{verso.position}}", "text.reserved_unknown")]
    [InlineData("{{verso.secret}}", "text.reserved_unknown")]
    [InlineData("{{a | left}}", "text.filter_invalid")]
    [InlineData("{{a | zeros:0}}", "text.filter_invalid")]
    [InlineData("{{a | left:5000}}", "text.filter_invalid")]
    [InlineData("{{a | date:yyyy}}", "text.filter_invalid")]
    [InlineData("{{a | shout}}", "text.filter_unknown")]
    public void A_template_mistake_is_found_before_any_data(string text, string code)
    {
        Assert.Equal(code, Code(text));
    }

    [Fact]
    public void At_most_twenty_blocks()
    {
        var text = string.Concat(Enumerable.Repeat("{{#if a}}\nx\n{{/if}}\n", 21));
        Assert.Equal("text.block_invalid", Code(text));
        Assert.Null(TextDocumentTemplate.Parse(string.Concat(Enumerable.Repeat("{{#if a}}\nx\n{{/if}}\n", 20))).Problem);
    }

    [Fact]
    public void At_most_a_hundred_thousand_repeated_items()
    {
        var many = Parse("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("1", TextDocumentTemplate.MaxItems + 1)) + "] }");
        var issue = Assert.Single(Issues("{{#each rows as r}}\nx\n{{/each}}", data: many));
        Assert.Equal("text.too_many_items", issue.GetProperty("code").GetString());

        var enough = Parse("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("1", TextDocumentTemplate.MaxItems)) + "] }");
        Assert.Equal(TextDocumentTemplate.MaxItems, Render("{{#each rows as r}}\nx\n{{/each}}", data: enough).Repeated);
    }

    [Fact]
    public void Greek_ebcdic_holds_greek_letters()
    {
        var bytes = Render("ΑΒΓ {{batch.id}}", Options("", 8, encoding: "ibm875")).Bytes!;
        Assert.Equal(8, bytes.Length);
        Assert.Equal("ΑΒΓ B-17", GenerateTextStep.EncodingFor("ibm875")!.GetString(bytes));
    }

    [Fact]
    public void Issues_stop_after_twenty()
    {
        var many = Parse("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("{}", 30)) + "] }");
        var issues = Issues("{{#each rows as r}}\n{{r.missing}}\n{{/each}}", data: many);
        Assert.Equal(21, issues.Count);
        Assert.Equal("text.more_issues", issues[^1].GetProperty("code").GetString());
    }

    [Fact]
    public void Messages_never_hold_a_value()
    {
        var data = Parse("""{ "secret": "Sensitive-Value-123", "rows": [ { "v": "Sensitive-Value-123" } ] }""");
        string[] templates = ["{{secret | left:3}}", "{{secret | zeros:4}}", "{{secret | decimals:2}}", "{{secret | date:yyyymmdd}}", "{{#each rows as r}}\n{{r.v | right:2}}\n{{/each}}"];
        foreach (var template in templates)
        {
            foreach (var issue in Issues(template, data: data))
            {
                Assert.DoesNotContain("Sensitive", issue.GetRawText());
            }
        }

        Assert.DoesNotContain("Ν", JsonSerializer.Serialize(Issues("{{#each payments as p}}\n{{p.name}}\n{{/each}}", Options(encoding: "iso-8859-1"))));
    }

    [Fact]
    public void Check_names_the_setting_at_fault()
    {
        static List<(string Field, string Code)> Check(string json) =>
            [.. GenerateTextStep.Check(Parse(json)).Select(p => (p.Field, p.Code))];

        Assert.Empty(Check("""{ "text": "x", "lineEnd": "crlf", "recordLength": "", "encoding": "ibm037", "overflow": "cut" }"""));
        Assert.Contains(("text", "text.template_invalid"), Check("""{ "text": "" }"""));
        Assert.Contains(("lineEnd", "config.invalid"), Check("""{ "text": "x", "lineEnd": "cr" }"""));
        Assert.Contains(("recordLength", "config.invalid"), Check("""{ "text": "x", "lineEnd": "none" }"""));
        Assert.Contains(("recordLength", "config.invalid"), Check("""{ "text": "x", "recordLength": "4001" }"""));
        Assert.Contains(("recordLength", "config.invalid"), Check("""{ "text": "x", "recordLength": "abc" }"""));
        Assert.Contains(("encoding", "config.invalid"), Check("""{ "text": "x", "encoding": "utf-16" }"""));
        Assert.Contains(("text", "config.invalid"), Check("""{ "text": "Ω {{a}}", "encoding": "iso-8859-1" }"""));
        Assert.Contains(("overflow", "config.invalid"), Check("""{ "text": "x", "overflow": "wrap" }"""));
    }

    [Fact]
    public void File_names_keep_a_text_ending_or_get_txt()
    {
        Assert.Equal(".dat", GenerateTextStep.ExtensionOf("PAYMENTS.DAT"));
        Assert.Equal(".prn", GenerateTextStep.ExtensionOf("labels.prn"));
        Assert.Equal(".txt", GenerateTextStep.ExtensionOf("report"));
        Assert.Equal(".txt", GenerateTextStep.ExtensionOf("report.csv"));
    }

    [Fact]
    public void Records_have_their_widths()
    {
        const string template = "{{#each payments as p}}\n{{p.reference | left:8}}{{p.amount | implied:2 | zeros:10}}{{batch.date | date:yyyymmdd}}\n{{/each}}";
        var file = Text(template, Options("\r\n", 26));
        Assert.Equal("PAY-1   000001505020261224\r\nPAY-2   -00000122520261224\r\n", file);
    }

    [Fact]
    public void A_fixed_width_file_reads_back_with_the_parse_steps_layout_and_checks()
    {
        const string template = """
            H{{batch.date | date:yyyymmdd}}{{batch.bank | left:4}}
            {{#each rows as r}}
            D{{r.account | left:14}}{{r.amount | implied:2 | zeros:13}}{{r.type}}
            {{/each}}
            T{{rows | count | zeros:8}}{{rows | sum:amount | implied:2 | zeros:15}}{{credits | implied:2 | zeros:15}}
            """;
        const string layout = """
            [H = header]
            fileDate = 2-9   | date yyyyMMdd
            bank     = 10-13
            [D = rows[]]
            account  = 2-15
            amount   = 16-28 | number 2
            type     = 29
            [T = trailer]
            count    = 2-9   | number
            total    = 10-24 | number 2
            credits  = 25-39 | number 2
            """;
        var data = Parse("""
            { "batch": { "date": "2026-12-24", "bank": "SYNB" }, "credits": 15,
              "rows": [ { "account": "CY000000000001", "amount": 15, "type": "C" }, { "account": "CY000000000002", "amount": 25.5, "type": "D" } ] }
            """);
        var file = Text(template, Options("\r\n"), data);

        var config = new System.Text.Json.Nodes.JsonObject
        {
            ["source"] = "content", ["format"] = "fixed", ["encoding"] = "utf-8", ["records"] = "one", ["listField"] = "rows", ["layout"] = layout,
            ["checks"] = "trailer.count = count rows\ntrailer.total = sum rows.amount\ntrailer.credits = sum rows.amount where type = C",
            ["recordTypeAt"] = "1", ["recordLength"] = "",
        };
        var parsed = RecordParser.Parse(JsonSerializer.SerializeToElement(config), JsonSerializer.SerializeToElement(new { content = file }));
        Assert.True(parsed.Data is not null, parsed.Issue?.Code + ": " + parsed.Issue?.Message);
        var back = parsed.Data!.Value;
        Assert.Equal("2026-12-24", back.GetProperty("header").GetProperty("fileDate").GetString());
        Assert.Equal(25.5m, back.GetProperty("rows")[1].GetProperty("amount").GetDecimal());
        Assert.Equal(40.5m, back.GetProperty("trailer").GetProperty("total").GetDecimal());
    }
}
