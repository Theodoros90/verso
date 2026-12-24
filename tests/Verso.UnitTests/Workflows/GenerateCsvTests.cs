using System.Globalization;
using System.Text;
using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Workflows;

/// <summary>The CSV writer and the settings of the Generate CSV step (ADR 0075).</summary>
public sealed class GenerateCsvTests
{
    private static readonly JsonElement Data = Parse("""
        { "rows": [
            { "name": "Kestrel, Ltd", "amount": 150.50, "date": "2026-12-24", "at": "2026-12-24T09:30", "ok": true, "note": "say \"hi\"" },
            { "name": "=HYPERLINK(\"x\")", "amount": -12.5, "date": "2026-01-02T08:05:09", "ok": false, "note": null, "group": { "a": 1 } } ],
          "secret": "Sensitive-Value-123" }
        """);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Config(string json) => Parse(json);

    private static CsvOptions Options(string settings = "{}")
    {
        var (options, field, problem) = GenerateCsvStep.Options(Config(settings));
        Assert.True(options is not null, $"{field}: {problem}");
        return options!;
    }

    private static IReadOnlyList<ExcelColumn> Columns(string lines)
    {
        var (columns, problem) = ExcelRows.ParseColumns(lines);
        Assert.Null(problem);
        return columns;
    }

    private static string Csv(string columns, string settings = "{}", JsonElement? data = null, string list = "rows")
    {
        var result = CsvWriter.Write(data ?? Data, list, Columns(columns), Options(settings));
        Assert.Empty(result.Issues);
        return Encoding.UTF8.GetString(result.Bytes!);
    }

    private static List<JsonElement> Issues(string columns, string settings = "{}", JsonElement? data = null, string list = "rows")
    {
        var result = CsvWriter.Write(data ?? Data, list, Columns(columns), Options(settings));
        Assert.Null(result.Bytes);
        return [.. result.Issues.Select(i => JsonSerializer.SerializeToElement(i))];
    }

    [Fact]
    public void Writes_a_header_and_one_row_per_item_quoting_only_when_needed()
    {
        Assert.Equal(
            "Name,Amount,Note\r\n\"Kestrel, Ltd\",150.50,\"say \"\"hi\"\"\"\r\n\"=HYPERLINK(\"\"x\"\")\",-12.5,\r\n",
            Csv("Name = name\nAmount = amount\nNote = note"));
    }

    [Fact]
    public void Every_field_can_be_quoted_and_the_header_left_out()
    {
        Assert.Equal("\"150.50\"\n\"-12.5\"\n", Csv("Amount = amount", """{ "quote": "all", "header": false, "lineEnd": "lf" }"""));
    }

    [Theory]
    [InlineData(";", "A;B\r\n1;x\r\n")]
    [InlineData("tab", "A\tB\r\n1\tx\r\n")]
    [InlineData("|", "A|B\r\n1|x\r\n")]
    public void Every_separator(string separator, string expected) =>
        Assert.Equal(expected, Csv("A = a\nB = b", $$"""{ "separator": "{{separator}}" }""", Parse("""{ "rows": [ { "a": 1, "b": "x" } ] }""")));

    [Fact]
    public void A_field_holding_the_separator_or_a_line_break_is_quoted()
    {
        Assert.Equal("A\r\n\"a;b\"\r\n\"l1\nl2\"\r\n", Csv("A = a", """{ "separator": ";" }""", Parse("""{ "rows": [ { "a": "a;b" }, { "a": "l1\nl2" } ] }""")));
    }

    [Fact]
    public void Numbers_keep_their_digits_and_take_the_decimal_mark_under_any_culture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("el-GR");
            var data = Parse("""{ "rows": [ { "a": 150.50, "b": "1234.5", "c": 1E+3, "d": 123456789012345678901234567890 } ] }""");
            Assert.Equal("150,50;1234,5;1E+3;123456789012345678901234567890;150.50\r\n",
                Csv("A = a\nB = b | number\nC = c\nD = d\nE = a | text", """{ "separator": ";", "decimal": ",", "header": false }""", data));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("yyyy-mm-dd", "2026-12-24,2026-12-24 09:30,2026-01-02 08:05:09")]
    [InlineData("dd/mm/yyyy", "24/12/2026,24/12/2026 09:30,02/01/2026 08:05:09")]
    [InlineData("mm/dd/yyyy", "12/24/2026,12/24/2026 09:30,01/02/2026 08:05:09")]
    [InlineData("dd.mm.yyyy", "24.12.2026,24.12.2026 09:30,02.01.2026 08:05:09")]
    [InlineData("yyyymmdd", "20261224,20261224 09:30,20260102 08:05:09")]
    public void Dates_are_written_in_the_chosen_form(string form, string expected)
    {
        var data = Parse("""{ "rows": [ { "a": "2026-12-24", "b": "2026-12-24T09:30", "c": "2026-01-02T08:05:09" } ] }""");
        Assert.Equal(expected + "\r\n", Csv("A = a | date\nB = b | date\nC = c | date", $$"""{ "dateFormat": "{{form}}", "header": false }""", data));
    }

    [Fact]
    public void Missing_or_null_values_are_empty_fields_and_booleans_are_true_or_false()
    {
        Assert.Equal("true,\r\nfalse,\r\n", Csv("Ok = ok\nGone = nowhere", """{ "header": false }"""));
    }

    [Fact]
    public void Neutralise_prefixes_text_that_starts_like_a_formula_but_never_a_number()
    {
        var data = Parse("""{ "rows": [ { "t": "=1+1", "u": "-cmd", "v": "@SUM(A1)", "w": "+x", "n": -12.5, "s": "-5", "ok": "plain" } ] }""");

        Assert.Equal("'=1+1,'-cmd,'@SUM(A1),'+x,-12.5,-5,plain\r\n",
            Csv("T = t\nU = u\nV = v\nW = w\nN = n\nS = s | number\nOk = ok", """{ "formulas": "neutralise", "header": false }""", data));
        Assert.Equal("=1+1,-cmd\r\n", Csv("T = t\nU = u", """{ "header": false }""", data));
    }

    [Fact]
    public void Utf8_with_bom_adds_the_mark_once_and_plain_utf8_none()
    {
        var columns = Columns("Name = name");
        var data = Parse("""{ "rows": [ { "name": "Ελληνικά" } ] }""");

        var bom = CsvWriter.Write(data, "rows", columns, Options("""{ "encoding": "utf-8-bom" }""")).Bytes!;
        var plain = CsvWriter.Write(data, "rows", columns, Options()).Bytes!;

        Assert.Equal([0xEF, 0xBB, 0xBF], bom[..3]);
        Assert.Equal(plain, bom[3..]);
        Assert.NotEqual(0xEF, plain[0]);
    }

    [Fact]
    public void Greek_is_written_in_windows_1253_and_a_character_it_cannot_hold_is_refused()
    {
        var bytes = CsvWriter.Write(Parse("""{ "rows": [ { "name": "Αθήνα" } ] }"""), "rows", Columns("Name = name"), Options("""{ "encoding": "windows-1253", "header": false }""")).Bytes!;
        Assert.Equal("Αθήνα\r\n", CodePagesEncodingProvider.Instance.GetEncoding(1253)!.GetString(bytes));

        var issue = Assert.Single(Issues("Name = name", """{ "encoding": "iso-8859-1" }""", Parse("""{ "rows": [ { "name": "Αθήνα" } ] }""")));
        Assert.Equal("csv.character_invalid", issue.GetProperty("code").GetString());
        Assert.Equal(1, issue.GetProperty("row").GetInt32());
        Assert.Equal("Name", issue.GetProperty("column").GetString());
    }

    [Fact]
    public void Data_faults_are_issues_that_never_repeat_a_value()
    {
        var data = Parse("""
            { "rows": [ { "g": { "a": 1 }, "n": "Sensitive-Value-123", "d": "24/12/2026", "b": true, "c": "a\u0000b", "s": "x\ud800y" }, "Sensitive-Value-456" ] }
            """);

        var issues = Issues("G = g\nN = n | number\nD = d | date\nB = b | number\nC = c\nS = s", data: data);

        Assert.Equal(
            ["csv.value_not_scalar", "csv.value_invalid", "csv.value_invalid", "csv.value_invalid", "csv.character_invalid", "csv.character_invalid", "csv.row_invalid"],
            issues.Select(i => i.GetProperty("code").GetString()));
        Assert.DoesNotContain(issues, i => i.GetRawText().Contains("Sensitive", StringComparison.Ordinal));
    }

    [Fact]
    public void A_list_the_data_does_not_have_or_that_is_not_one_is_refused()
    {
        Assert.Equal("csv.list_missing", Issues("A = a", list: "nope")[0].GetProperty("code").GetString());
        Assert.Equal("csv.list_invalid", Issues("A = a", list: "secret")[0].GetProperty("code").GetString());
    }

    [Fact]
    public void An_empty_list_gives_the_header_only_or_an_empty_file()
    {
        var data = Parse("""{ "rows": [] }""");
        Assert.Equal("A\r\n", Csv("A = a", data: data));
        Assert.Equal("", Csv("A = a", """{ "header": false }""", data));
    }

    [Fact]
    public void Too_many_rows_and_more_than_twenty_issues_are_capped()
    {
        var many = Parse("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("{}", CsvWriter.MaxRows + 1)) + "] }");
        Assert.Equal("csv.too_many_rows", Assert.Single(Issues("A = a", data: many)).GetProperty("code").GetString());

        var bad = Parse("{ \"rows\": [" + string.Join(",", Enumerable.Repeat("1", 30)) + "] }");
        var issues = Issues("A = a", data: bad);
        Assert.Equal(CsvWriter.MaxIssues + 1, issues.Count);
        Assert.Equal("csv.more_issues", issues[^1].GetProperty("code").GetString());
    }

    [Fact]
    public void A_file_over_the_size_limit_is_refused()
    {
        var big = new string('x', 1_000_000);
        var data = Parse("{ \"rows\": [" + string.Join(",", Enumerable.Repeat($"{{ \"a\": \"{big}\" }}", 27)) + "] }");

        Assert.Equal("csv.too_large", Assert.Single(Issues("A = a", data: data)).GetProperty("code").GetString());
    }

    // Settings checked without data -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{ "list": "rows", "columns": "A = a", "separator": ",", "decimal": "," }""", "decimal")]
    [InlineData("""{ "list": "rows", "columns": "A = a", "separator": "x" }""", "separator")]
    [InlineData("""{ "list": "rows", "columns": "A = a", "dateFormat": "dd-mm-yy" }""", "dateFormat")]
    [InlineData("""{ "list": "rows", "columns": "A = a", "encoding": "ibm037" }""", "encoding")]
    [InlineData("""{ "list": "not a path", "columns": "A = a" }""", "list")]
    [InlineData("""{ "list": "rows", "columns": "A" }""", "columns")]
    [InlineData("""{ "list": "rows", "columns": "Αξία = a", "encoding": "iso-8859-1" }""", "columns")]
    public void Settings_that_cannot_be_used_are_refused(string config, string field) =>
        Assert.Equal(field, Assert.Single(GenerateCsvStep.Check(Config(config))).Field);

    [Fact]
    public void A_step_saved_with_only_the_list_and_columns_uses_the_defaults()
    {
        Assert.Empty(GenerateCsvStep.Check(Config("""{ "list": "rows", "columns": "A = a", "decimal": ",", "separator": ";" }""")));
        var options = Options("""{ "list": "rows" }""");
        Assert.Equal(new CsvOptions(',', '.', "yyyy'-'MM'-'dd", false, "\r\n", "utf-8", false, true), options);
    }
}
