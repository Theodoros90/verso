using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>How a Form submission step checks the submitted data against its form, and which forms it accepts (ADR 0043).</summary>
public sealed class FormSubmissionStepTests
{
    private static FormField[] Form(params FormField[] fields) => fields;

    private static FormField F(string path, string type, bool required = true, params string[] options) => new(path.ToUpperInvariant(), path, type, required, options);

    private static IReadOnlyList<(string Code, string Message, string Field)> Check(string data, IReadOnlyList<FormField> form)
    {
        using var document = JsonDocument.Parse(data);
        return FormSubmissionStep.Check(document.RootElement, form);
    }

    [Fact]
    public void Data_that_answers_every_field_has_no_issues()
    {
        var form = Form(F("customer.id", "text"), F("amount", "number"), F("due", "date"), F("urgent", "yes-no"), F("kind", "choice", true, "Agreement", "Letter"));

        Assert.Empty(Check("""{ "customer": { "id": "C-001" }, "amount": 12.5, "due": "2026-12-31", "urgent": false, "kind": "Letter" }""", form));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{ "customer": null }""")]
    [InlineData("""{ "customer": { "id": "   " } }""")]
    public void A_required_answer_that_is_missing_null_or_blank_is_an_issue(string data)
    {
        var issue = Assert.Single(Check(data, Form(F("customer.id", "text"))));

        Assert.Equal(("form.answer_missing", "customer.id"), (issue.Code, issue.Field));
    }

    [Fact]
    public void An_optional_answer_may_be_left_out() => Assert.Empty(Check("""{}""", Form(F("note", "text", required: false), F("urgent", "yes-no", required: false))));

    [Theory]
    [InlineData("number", """{ "v": "12" }""")]
    [InlineData("date", """{ "v": "31/12/2026" }""")]
    [InlineData("date", """{ "v": "2026-02-30" }""")]
    [InlineData("date", """{ "v": 20261231 }""")]
    [InlineData("yes-no", """{ "v": "yes" }""")]
    [InlineData("text", """{ "v": 12 }""")]
    [InlineData("text", """{ "v": { "a": 1 } }""")]
    [InlineData("choice", """{ "v": "letter" }""")]  // choices match exactly
    [InlineData("choice", """{ "v": 1 }""")]
    public void An_answer_of_the_wrong_type_is_an_issue_that_never_repeats_the_value(string type, string data)
    {
        var issue = Assert.Single(Check(data, Form(F("v", type, true, "Agreement", "Letter"))));

        Assert.Equal(("form.answer_invalid", "v"), (issue.Code, issue.Field));
        Assert.DoesNotContain("letter", issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("31/12", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_longer_than_the_limit_is_an_issue() =>
        Assert.Single(Check($$"""{ "v": "{{new string('x', FormSubmissionStep.MaxTextLength + 1)}}" }""", Form(F("v", "text"))));

    [Fact]
    public void Fields_reads_the_rows_with_a_path_and_parses_choices()
    {
        using var config = JsonDocument.Parse("""
            { "fields": [
              { "label": "", "path": "a", "type": "text" },
              { "label": "No path", "path": "  ", "type": "text" },
              { "label": "Kind", "path": "kind", "type": "choice", "options": "One, Two ,, Three", "required": true } ] }
            """);

        var fields = FormSubmissionStep.Fields(config.RootElement);

        Assert.Equal(2, fields.Count);
        Assert.Equal("a", fields[0].Label); // no label: the path
        Assert.Equal(["One", "Two", "Three"], fields[1].Options);
        Assert.True(fields[1].Required);
    }

    [Theory]
    [InlineData("""[ { "label": "A", "path": "a", "type": "text" }, { "label": "B", "path": "b.c", "type": "number" } ]""", null)]
    [InlineData("""[ { "label": "A", "path": "", "type": "text" } ]""", "fields[0].path")]
    [InlineData("""[ { "label": "A", "path": "a b", "type": "text" } ]""", "fields[0].path")]
    [InlineData("""[ { "label": "A", "path": "x.__proto__", "type": "text" } ]""", "fields[0].path")]
    [InlineData("""[ { "label": "A", "path": "a", "type": "text" }, { "label": "B", "path": "a", "type": "text" } ]""", "fields[1].path")]
    [InlineData("""[ { "label": "A", "path": "a.b", "type": "text" }, { "label": "B", "path": "a", "type": "text" } ]""", "fields[1].path")]
    [InlineData("""[ { "label": " ", "path": "a", "type": "text" } ]""", "fields[0].label")]
    [InlineData("""[ { "label": "A", "path": "a", "type": "choice", "options": " , " } ]""", "fields[0].options")]
    [InlineData("""[ { "label": "A", "path": "a", "type": "choice", "options": "One, One" } ]""", "fields[0].options")]
    public void Problems_names_the_setting_to_fix(string fields, string? expected)
    {
        using var config = JsonDocument.Parse($$"""{ "fields": {{fields}} }""");

        var problems = FormSubmissionStep.Problems(config.RootElement).ToList();

        if (expected is null)
        {
            Assert.Empty(problems);
        }
        else
        {
            Assert.Equal(expected, Assert.Single(problems).Field);
        }
    }
}
