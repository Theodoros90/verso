using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>The exact rules of Check data with AI (ADR 0091): Verso checks them, the model never does.</summary>
public sealed class DataRulesTests
{
    private const string Record = """
        { "invoice": { "number": "INV-1", "date": "2026-11-02", "dueDate": "2026-12-02", "blank": " ", "flag": true },
          "payment": { "iban": "CY17002001280000001200527600", "reference": "INV-1" },
          "lines": [ { "amount": 0.1, "qty": 1 }, { "amount": 0.2, "qty": null } ], "none": [],
          "totals": { "net": 0.3, "vat": 0.05, "gross": 0.35, "off": 0.31, "huge": 79228162514264337593543950335, "long": 1.00000000000000000000000000001, "text": "0.3" } }
        """;

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static List<DataFinding> Check(string rules, string data = Record)
    {
        var (parsed, problem) = DataRules.Parse(rules);
        Assert.Null(problem);
        return DataRules.Check(parsed, Json(data));
    }

    [Theory]
    [InlineData("required invoice.number")]
    [InlineData("iban payment.iban")]
    [InlineData("date invoice.missing")] // as in Validate data: a type check doesn't demand the value
    [InlineData("invoice.dueDate >= invoice.date")]
    [InlineData("invoice.dueDate>invoice.date")]
    [InlineData("payment.reference = invoice.number")]
    [InlineData("totals.net = sum lines.amount")] // 0.1 + 0.2 is exactly 0.3
    [InlineData("totals.gross = totals.net + totals.vat")]
    [InlineData("totals.net = totals.gross-totals.vat")]
    [InlineData("totals.off = sum lines.amount within 0.01")]
    [InlineData("totals.off <= totals.net within 0.01")]
    [InlineData("totals.net < totals.gross")]
    [InlineData("totals.net >= sum none.amount")]
    public void A_rule_that_holds_finds_nothing(string rule) => Assert.Empty(Check(rule));

    [Theory]
    [InlineData("required invoice.blank", "missing", "invoice.blank")]
    [InlineData("required none", "missing", "none")]
    [InlineData("number totals.text", "invalid", "totals.text")]
    [InlineData("invoice.date >= invoice.dueDate", "inconsistent", "invoice.date")]
    [InlineData("totals.off = sum lines.amount", "inconsistent", "totals.off")]
    [InlineData("totals.off = sum lines.amount within 0.001", "inconsistent", "totals.off")]
    [InlineData("totals.net = totals.gross", "inconsistent", "totals.net")]
    // What can't be compared is found too, never skipped.
    [InlineData("invoice.date <= invoice.other", "missing", "invoice.other")]
    [InlineData("totals.net = sum lines.qty", "missing", "lines[1].qty")]
    [InlineData("totals.net = sum other.amount", "missing", "other")]
    [InlineData("totals.net = sum totals.net", "invalid", "totals")]
    [InlineData("totals.net = totals.text", "invalid", "totals.net")]
    [InlineData("invoice.flag = invoice.number", "invalid", "invoice.flag")]
    [InlineData("invoice.number > payment.reference", "invalid", "invoice.number")]
    [InlineData("totals.net = invoice.date + totals.vat", "invalid", "invoice.date")]
    [InlineData("invoice.dueDate = invoice.date within 1", "invalid", "invoice.dueDate")]
    [InlineData("totals.long = totals.net", "invalid", "totals.long")]
    [InlineData("totals.net = totals.vat + totals.long", "invalid", "totals.long")]
    public void A_rule_that_fails_names_its_field_and_no_value(string rule, string kind, string field)
    {
        var finding = Assert.Single(Check(rule));
        Assert.Equal((kind, field, "rule"), (finding.Kind, finding.Field, finding.Source));
        Assert.Contains("rule line 1", finding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("INV-1", finding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("2026", finding.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void Numbers_too_large_to_add_are_found_and_the_other_field_is_named()
    {
        var rows = string.Join(',', Enumerable.Repeat("""{ "x": 9999999999999999999999999999 }""", 9));
        Assert.Contains("too large", Assert.Single(Check("total = sum rows.x", $$"""{ "total": 1, "rows": [{{rows}}] }""")).Explanation, StringComparison.Ordinal);
        Assert.Equal("invoice.dueDate", Assert.Single(Check("\n\ninvoice.date = invoice.dueDate")).OtherField);
    }

    [Theory]
    [InlineData("required")]
    [InlineData("must invoice.number")]
    [InlineData("required lines[0].amount")]
    [InlineData("a = ")]
    [InlineData("a = b +")]
    [InlineData("a = b c")]
    [InlineData("a = sum lines")]
    [InlineData("a = 5")]
    [InlineData("a + b = c")]
    [InlineData("a = b = c")]
    [InlineData("a == b")]
    [InlineData("a = b within x")]
    [InlineData("a < b within 1")]
    public void A_line_that_is_no_rule_is_a_problem_that_names_the_line(string rule) =>
        Assert.StartsWith("Rule line 2:", DataRules.Parse("required a\n" + rule).Problem, StringComparison.Ordinal);

    [Fact]
    public void Empty_is_fine_and_there_are_limits()
    {
        Assert.Equal((0, null), (DataRules.Parse(" \n ").Rules.Count, DataRules.Parse(null).Problem));
        Assert.Null(DataRules.Parse(string.Join('\n', Enumerable.Repeat("required a", DataRules.MaxRules))).Problem);
        Assert.NotNull(DataRules.Parse(string.Join('\n', Enumerable.Repeat("required a", DataRules.MaxRules + 1))).Problem);
        Assert.NotNull(DataRules.Parse(new string('x', DataRules.MaxLength + 1)).Problem);
    }
}
