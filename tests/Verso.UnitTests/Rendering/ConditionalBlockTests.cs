using System.Text.Json;
using Verso.Rendering;
using Verso.Rendering.Docx;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using static Verso.UnitTests.Rendering.TestFiles;

namespace Verso.UnitTests.Rendering;

/// <summary>"Show when" on any element (ADR 0062): parsing, rules and groups, and HTML / Word output.</summary>
public sealed class ConditionalBlockTests
{
    private const string Data = """
        { "invoice": { "number": "INV-7", "daysOverdue": 21, "currency": "EUR", "note": "  ", "dueDate": "2026-12-01",
                       "paid": false, "lines": [], "tags": ["a"], "amount": "1500.50", "paidAmount": 900, "total": 1500.5,
                       "reminderDate": "2026-12-01" },
          "customer": { "type": "retail" } }
        """;

    private static string Body(string showWhen, string text = "Overdue {{invoice.number}}") =>
        $$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "c1", "type": "text", "spaceBeforeMm": 4, "showWhen": {{showWhen}}, "props": { "text": "{{text}}" } } ] } }""";

    private static ShowCondition Condition(string showWhen) => ParseValid(Body(showWhen)).Body.Blocks[0].ShowWhen!;

    private static bool Holds(string showWhen) => ShowConditions.Holds(Condition(showWhen), Json(Data));

    private static bool Rule(string path, string op, string? value = null) =>
        Holds(value is null ? $$"""{ "path": "{{path}}", "op": "{{op}}" }""" : $$"""{ "path": "{{path}}", "op": "{{op}}", "value": "{{value}}" }""");

    // ----- Parser -----

    [Fact]
    public void Parse_ReadsARule()
    {
        Assert.Equal(new ConditionRule("invoice.daysOverdue", ConditionOp.Greater, "14"), Condition("""{ "path": "invoice.daysOverdue", "op": "greater", "value": "14" }"""));
        Assert.Equal(new ConditionRule("invoice.paidAmount", ConditionOp.Less, null, "invoice.total"), Condition("""{ "path": "invoice.paidAmount", "op": "less", "field": "invoice.total" }"""));
        Assert.Null(ParseValid("""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "t", "type": "text", "props": { "text": "x" } } ] } }""").Body.Blocks[0].ShowWhen);
    }

    [Fact]
    public void Parse_ReadsNestedGroups()
    {
        var group = Assert.IsType<ConditionGroup>(Condition("""
            { "match": "all", "rules": [
              { "path": "invoice.daysOverdue", "op": "greater", "value": "14" },
              { "match": "any", "rules": [ { "path": "invoice.currency", "op": "equals", "value": "EUR" }, { "path": "customer.type", "op": "equals", "value": "retail" } ] } ] }
            """));
        Assert.True(group.MatchAll);
        var inner = Assert.IsType<ConditionGroup>(group.Rules[1]);
        Assert.False(inner.MatchAll);
        Assert.Equal(2, inner.Rules.Count);
    }

    [Theory]
    [InlineData("""{ "path": "a", "op": "between", "value": "1" }""", "showWhen.op")]
    [InlineData("""{ "path": "a b", "op": "equals", "value": "1" }""", "showWhen.path")]
    [InlineData("""{ "path": "a", "op": "equals" }""", "showWhen.value")]
    [InlineData("""{ "path": "a", "op": "equals", "value": "1", "field": "b" }""", "showWhen.value")]
    [InlineData("""{ "path": "a", "op": "equals", "value": "" }""", "showWhen.value")]
    [InlineData("""{ "path": "a", "op": "equals", "field": "b c" }""", "showWhen.field")]
    [InlineData("""{ "path": "a", "op": "filled", "value": "x" }""", "showWhen.value")]
    [InlineData("""{ "path": "a", "op": "filled", "field": "b" }""", "showWhen.field")]
    [InlineData("""{ "path": "a", "op": "equals", "value": "1", "extra": 1 }""", "showWhen.extra")]
    [InlineData("""{ "path": "a", "op": "equals", "value": 1 }""", "showWhen.value")]
    [InlineData("\"a > 1\"", "showWhen")]
    [InlineData("""{ "match": "some", "rules": [ { "path": "a", "op": "filled" } ] }""", "showWhen.match")]
    [InlineData("""{ "match": "all", "rules": [] }""", "showWhen.rules")]
    [InlineData("""{ "match": "all", "rules": [ { "path": "a", "op": "nope" } ] }""", "showWhen.rules[0].op")]
    [InlineData("""{ "match": "all", "rules": [ { "match": "any", "rules": [ { "match": "all", "rules": [ { "match": "any", "rules": [ { "path": "a", "op": "filled" } ] } ] } ] } ] }""", ".rules")]
    public void Parse_RefusesABadRule(string showWhen, string errorPath)
    {
        var (layout, errors) = LayoutParser.Parse(Body(showWhen));
        Assert.Null(layout);
        Assert.Contains(errors, e => e.Path.EndsWith(errorPath, StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_LimitsTheNumberOfRules()
    {
        var rules = string.Join(",", Enumerable.Range(0, 20).Select(_ => """{ "path": "a", "op": "filled" }"""));
        var tooMany = $$"""{ "match": "all", "rules": [ { "match": "all", "rules": [{{rules}}] }, { "match": "all", "rules": [{{rules}}] } ] }""";
        var (layout, errors) = LayoutParser.Parse(Body(tooMany));
        Assert.Null(layout);
        Assert.Contains(errors, e => e.Message.Contains("at most 30", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("table", """{ "binding": "invoice.lines", "columns": [ { "header": "A", "binding": "amount" } ] }""")]
    [InlineData("barcode", """{ "format": "code128", "value": "{{invoice.number}}" }""")]
    [InlineData("divider", "{}")]
    [InlineData("signature", "{}")]
    public void Parse_AnyBodyElementCanHaveARule(string type, string props) =>
        Assert.NotNull(ParseValid($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "e", "type": "{{type}}", "showWhen": { "path": "a", "op": "filled" }, "props": {{props}} } ] } }""").Body.Blocks[0].ShowWhen);

    [Fact]
    public void Parse_HeaderAndFooterElementsCanHaveARule()
    {
        var layout = ParseValid("""
            { "layoutSchemaVersion": 1,
              "header": { "heightMm": 20, "elements": [ { "id": "h", "type": "box", "xMm": 0, "yMm": 0, "widthMm": 10, "heightMm": 10, "showWhen": { "path": "a", "op": "filled" }, "props": {} } ] },
              "footer": { "heightMm": 20, "elements": [ { "id": "f", "type": "text", "xMm": 0, "yMm": 0, "widthMm": 10, "heightMm": 10, "showWhen": { "path": "a", "op": "empty" }, "props": { "text": "x" } } ] } }
            """);
        Assert.NotNull(layout.Header.Elements[0].ShowWhen);
        Assert.NotNull(layout.Footer.Elements[0].ShowWhen);
    }

    // ----- Rules -----

    [Theory]
    [InlineData("invoice.number", true)]
    [InlineData("invoice.daysOverdue", true)]
    [InlineData("invoice.paid", true)] // false is a value
    [InlineData("invoice.tags", true)]
    [InlineData("invoice.note", false)] // spaces only
    [InlineData("invoice.lines", false)] // empty list
    [InlineData("invoice.missing", false)]
    public void Filled_AndEmpty_AreOpposites(string path, bool filled)
    {
        Assert.Equal(filled, Rule(path, "filled"));
        Assert.Equal(!filled, Rule(path, "empty"));
    }

    [Theory]
    [InlineData("invoice.currency", "eur", true)] // case ignored
    [InlineData("invoice.currency", " EUR ", true)]
    [InlineData("invoice.currency", "USD", false)]
    [InlineData("invoice.daysOverdue", "21.0", true)] // numbers as numbers
    [InlineData("invoice.amount", "1500.5", true)] // a number held as text
    [InlineData("invoice.paid", "false", true)]
    [InlineData("invoice.dueDate", "2026-12-01", true)]
    public void Equals_AndNotEquals(string path, string value, bool equal)
    {
        Assert.Equal(equal, Rule(path, "equals", value));
        Assert.Equal(!equal, Rule(path, "not-equals", value));
    }

    [Theory]
    [InlineData("invoice.daysOverdue", "greater", "14", true)]
    [InlineData("invoice.daysOverdue", "greater", "21", false)]
    [InlineData("invoice.daysOverdue", "greater-or-equal", "21", true)]
    [InlineData("invoice.daysOverdue", "less", "100", true)] // 21 < 100 as numbers, though "21" > "100" as text
    [InlineData("invoice.daysOverdue", "less-or-equal", "20", false)]
    [InlineData("invoice.amount", "greater", "1000", true)]
    [InlineData("invoice.dueDate", "less", "2026-12-15", true)]
    [InlineData("invoice.dueDate", "greater", "2026-11-30", true)]
    [InlineData("invoice.currency", "greater", "A", false)] // text isn't compared by order
    [InlineData("invoice.dueDate", "greater", "5", false)] // a date and a number
    public void OrderComparisons_UseNumbersOrDates(string path, string op, string value, bool expected) =>
        Assert.Equal(expected, Rule(path, op, value));

    [Fact]
    public void AMissingValue_EqualsNothing()
    {
        Assert.False(Rule("invoice.missing", "equals", "x"));
        Assert.True(Rule("invoice.missing", "not-equals", "x"));
        Assert.False(Rule("invoice.missing", "greater", "1"));
        Assert.False(Rule("invoice.tags", "equals", "a")); // a list isn't a single value
    }

    [Theory]
    [InlineData("invoice.paidAmount", "less", "invoice.total", true)]
    [InlineData("invoice.total", "greater", "invoice.amount", false)] // 1500.5 and "1500.50" are equal numbers
    [InlineData("invoice.total", "equals", "invoice.amount", true)]
    [InlineData("invoice.dueDate", "equals", "invoice.reminderDate", true)]
    [InlineData("invoice.dueDate", "greater", "invoice.missing", false)]
    [InlineData("invoice.currency", "not-equals", "invoice.missing", true)]
    public void ARuleCanCompareWithAnotherField(string path, string op, string field, bool expected) =>
        Assert.Equal(expected, Holds($$"""{ "path": "{{path}}", "op": "{{op}}", "field": "{{field}}" }"""));

    // ----- Groups -----

    private const string Overdue = """{ "path": "invoice.daysOverdue", "op": "greater", "value": "14" }""";
    private const string Usd = """{ "path": "invoice.currency", "op": "equals", "value": "USD" }""";
    private const string Retail = """{ "path": "customer.type", "op": "equals", "value": "retail" }""";

    [Theory]
    [InlineData("all", Overdue + "," + Retail, true)]
    [InlineData("all", Overdue + "," + Usd, false)]
    [InlineData("any", Usd + "," + Retail, true)]
    [InlineData("any", Usd + "," + Usd, false)]
    public void AGroupMatchesAllOrAny(string match, string rules, bool expected) =>
        Assert.Equal(expected, Holds($$"""{ "match": "{{match}}", "rules": [ {{rules}} ] }"""));

    [Fact]
    public void GroupsNest()
    {
        // overdue AND (USD OR retail)
        Assert.True(Holds($$"""{ "match": "all", "rules": [ {{Overdue}}, { "match": "any", "rules": [ {{Usd}}, {{Retail}} ] } ] }"""));
        // USD OR (overdue AND not retail)
        Assert.False(Holds($$"""{ "match": "any", "rules": [ {{Usd}}, { "match": "all", "rules": [ {{Overdue}}, { "path": "customer.type", "op": "not-equals", "value": "retail" } ] } ] }"""));
    }

    // ----- HTML -----

    [Fact]
    public void Html_ShowsTheElementWhenTheRuleHolds()
    {
        var result = HtmlRenderer.Render(ParseValid(Body(Overdue)), A4, Json(Data), RenderMode.Final, "t");

        Assert.Contains("data-id=\"c1\"", result.Print.BodyHtml);
        Assert.Contains("Overdue INV-7", result.Print.BodyHtml);
        Assert.Contains("margin-top:4mm", result.Print.BodyHtml);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void Html_LeavesTheElementAndItsSpaceOut_WhenTheRuleDoesNotHold()
    {
        var result = HtmlRenderer.Render(ParseValid(Body(Usd, text: "Pay {{invoice.nothing}}")), A4, Json(Data), RenderMode.Final, "t");

        Assert.DoesNotContain("c1", result.Print.BodyHtml);
        Assert.DoesNotContain("c1", result.Html);
        Assert.DoesNotContain("margin-top:4mm", result.Print.BodyHtml);
        Assert.Empty(result.Issues); // the hidden text's tokens aren't resolved, so no binding.missing
    }

    [Fact]
    public void Html_HidesATable_WithoutReadingItsList()
    {
        var layout = ParseValid($$"""
            { "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "lines", "type": "table", "showWhen": { "path": "invoice.lines", "op": "filled" },
              "props": { "binding": "invoice.nowhere", "columns": [ { "header": "A", "binding": "amount" } ] } } ] } }
            """);
        var result = HtmlRenderer.Render(layout, A4, Json(Data), RenderMode.Final, "t");
        Assert.DoesNotContain("data-id=\"lines\"", result.Print.BodyHtml);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void Html_AMissingValueIsAWarning_NamingThePathOnly()
    {
        var result = HtmlRenderer.Render(ParseValid(Body("""{ "path": "invoice.reminder", "op": "equals", "value": "secret-value" }""")), A4, Json(Data), RenderMode.Final, "t");

        var issue = Assert.Single(result.Issues);
        Assert.Equal(IssueSeverity.Warning, issue.Severity);
        Assert.Equal("condition.missing", issue.Code);
        Assert.Equal("c1", issue.ElementId);
        Assert.Equal("invoice.reminder", issue.Path);
        Assert.DoesNotContain("secret-value", issue.Message);
    }

    [Fact]
    public void Html_TextThatCantBeOrdered_IsAWarning_WithoutTheValue()
    {
        var result = HtmlRenderer.Render(ParseValid(Body("""{ "path": "invoice.currency", "op": "greater", "value": "10" }""")), A4, Json(Data), RenderMode.Final, "t");
        var issue = Assert.Single(result.Issues);
        Assert.Equal("condition.not_comparable", issue.Code);
        Assert.DoesNotContain("EUR", issue.Message);
    }

    [Fact]
    public void Html_AnyGroup_StopsAtTheFirstRuleThatHolds()
    {
        // The missing field comes after a rule that already holds, so it isn't read and isn't reported.
        var result = HtmlRenderer.Render(ParseValid(Body($$"""{ "match": "any", "rules": [ {{Retail}}, { "path": "invoice.reminder", "op": "equals", "value": "x" } ] }""")), A4, Json(Data), RenderMode.Final, "t");
        Assert.Contains("data-id=\"c1\"", result.Print.BodyHtml);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void Html_AHeaderElementLeftOut_HasNoBox()
    {
        var layout = ParseValid("""
            { "layoutSchemaVersion": 1, "footer": { "heightMm": 20, "elements": [
              { "id": "copy", "type": "text", "xMm": 0, "yMm": 0, "widthMm": 50, "heightMm": 10, "showWhen": { "path": "invoice.paid", "op": "equals", "value": "true" }, "props": { "text": "PAID, page {{page}}" } },
              { "id": "due", "type": "text", "xMm": 0, "yMm": 10, "widthMm": 50, "heightMm": 10, "showWhen": { "path": "invoice.paid", "op": "equals", "value": "false" }, "props": { "text": "Due, page {{page}}" } } ] } }
            """);
        var result = HtmlRenderer.Render(layout, A4, Json(Data), RenderMode.Final, "t");

        Assert.DoesNotContain("PAID", result.Print.FooterTemplate);
        Assert.Contains("Due, page <span class=\"pageNumber\"></span>", result.Print.FooterTemplate);
        Assert.DoesNotContain("data-id=\"copy\"", result.Print.FooterTemplate);
        Assert.Contains("data-id=\"due\"", result.Print.FooterTemplate);
        Assert.Empty(result.Issues);
    }

    // ----- Word -----

    [Fact]
    public void Docx_AParagraphWhenTheRuleHolds_NothingOtherwise()
    {
        var shown = DocumentResolver.Resolve(ParseValid(Body(Retail)), A4, Json(Data), "t");
        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(shown.Body));
        Assert.Equal("Overdue INV-7", string.Concat(paragraph.Runs.Select(r => r.Text)));
        Assert.Equal(4, paragraph.SpaceBeforeMm);

        var hidden = DocumentResolver.Resolve(ParseValid(Body(Usd)), A4, Json(Data), "t");
        Assert.Empty(hidden.Body);
        Assert.Empty(hidden.Issues);
    }

    [Fact]
    public void Docx_HeaderElementsFollowTheirRules()
    {
        var layout = ParseValid("""
            { "layoutSchemaVersion": 1, "header": { "heightMm": 20, "elements": [
              { "id": "a", "type": "text", "xMm": 0, "yMm": 0, "widthMm": 50, "heightMm": 10, "showWhen": { "path": "invoice.lines", "op": "empty" }, "props": { "text": "No lines" } },
              { "id": "b", "type": "text", "xMm": 0, "yMm": 10, "widthMm": 50, "heightMm": 10, "showWhen": { "path": "invoice.lines", "op": "filled" }, "props": { "text": "Lines" } } ] } }
            """);
        var resolved = DocumentResolver.Resolve(layout, A4, Json(Data), "t");
        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(resolved.Header));
        Assert.Equal("No lines", paragraph.Runs[0].Text);
    }

    [Fact]
    public void ALayoutWithoutRules_RendersAsBefore()
    {
        var json = Fixture("invoice/layout.json");
        using var doc = JsonDocument.Parse(json);
        Assert.DoesNotContain("showWhen", json, StringComparison.Ordinal);
        Assert.All(ParseValid(json).Body.Blocks, b => Assert.Null(b.ShowWhen));
    }
}
