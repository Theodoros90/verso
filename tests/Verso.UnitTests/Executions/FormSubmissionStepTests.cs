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

    // ----- ADR 0070: Show when, repeating sections, file answers -----

    private static IReadOnlyList<FormField> FieldsOf(string rows)
    {
        using var config = JsonDocument.Parse($$"""{ "fields": {{rows}} }""");
        Assert.Empty(FormSubmissionStep.Problems(config.RootElement));
        return FormSubmissionStep.Fields(config.RootElement);
    }

    private const string Conditional = """
        [ { "label": "Urgent", "path": "urgent", "type": "yes-no" },
          { "label": "Reason", "path": "reason", "type": "text", "required": true, "showField": "urgent", "showOp": "equals", "showValue": "true" },
          { "label": "Amount", "path": "amount", "type": "number" },
          { "label": "Approver", "path": "approver", "type": "text", "required": true, "showField": "amount", "showOp": "greater", "showValue": "10000" } ]
        """;

    [Fact]
    public void A_field_shown_by_an_earlier_answer_is_required_only_then()
    {
        var form = FieldsOf(Conditional);

        Assert.Empty(Check("""{ "urgent": false, "amount": 50 }""", form));
        Assert.Equal(["reason"], Check("""{ "urgent": true, "amount": 50 }""", form).Select(i => i.Field));
        Assert.Equal(["approver"], Check("""{ "urgent": false, "amount": 25000 }""", form).Select(i => i.Field)); // numbers compare as numbers
        Assert.Empty(Check("""{ "urgent": true, "reason": "Court date", "amount": 25000, "approver": "J. Smith" }""", form));
    }

    [Fact]
    public void An_answer_to_a_hidden_field_is_an_issue_that_never_repeats_the_value()
    {
        var issue = Assert.Single(Check("""{ "urgent": false, "reason": "secret text" }""", FieldsOf(Conditional)));

        Assert.Equal(("form.answer_unexpected", "reason"), (issue.Code, issue.Field));
        Assert.DoesNotContain("secret", issue.Message, StringComparison.Ordinal);
    }

    private const string Holders = """
        [ { "label": "Account holders", "path": "holders", "type": "list", "min": 1, "max": 2 },
          { "label": "Name", "path": "name", "type": "text", "required": true, "section": "holders" },
          { "label": "Minor", "path": "minor", "type": "yes-no", "section": "holders" },
          { "label": "Guardian", "path": "guardian", "type": "text", "required": true, "section": "holders", "showField": "minor", "showOp": "equals", "showValue": "true" } ]
        """;

    [Fact]
    public void A_repeating_section_checks_each_item_and_its_count()
    {
        var form = FieldsOf(Holders);

        Assert.Empty(Check("""{ "holders": [ { "name": "A", "minor": false }, { "name": "B", "minor": true, "guardian": "C" } ] }""", form));
        Assert.Equal(["holders"], Check("""{ "holders": [] }""", form).Select(i => i.Field));
        Assert.Equal(["holders"], Check("""{}""", form).Select(i => i.Field));
        Assert.Equal(["holders"], Check("""{ "holders": [ { "name": "A" }, { "name": "B" }, { "name": "C" } ] }""", form).Select(i => i.Field));
        Assert.Equal(["holders[1].guardian"], Check("""{ "holders": [ { "name": "A", "minor": false }, { "name": "B", "minor": true } ] }""", form).Select(i => i.Field));
        Assert.Equal(["holders"], Check("""{ "holders": "A" }""", form).Select(i => i.Field));
    }

    [Fact]
    public void An_issue_in_an_item_names_the_item_by_number()
    {
        var issue = Assert.Single(Check("""{ "holders": [ { "name": "A" }, { "minor": false } ] }""", FieldsOf(Holders)));

        Assert.Contains("item 2 of 'Account holders'", issue.Message, StringComparison.Ordinal);
    }

    private const string Files = """
        [ { "label": "ID scan", "path": "idScan", "type": "file", "required": true, "accept": "PDF, PNG" },
          { "label": "Holders", "path": "holders", "type": "list" },
          { "label": "Mandate", "path": "mandate", "type": "file", "section": "holders" } ]
        """;

    [Fact]
    public void A_file_answer_names_an_uploaded_file_and_is_found_in_form_order()
    {
        var form = FieldsOf(Files);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var data = $$"""{ "idScan": { "id": "{{a}}", "fileName": "id.pdf" }, "holders": [ {}, { "mandate": { "id": "{{b}}" } } ] }""";

        Assert.Empty(Check(data, form));
        using var document = JsonDocument.Parse(data);
        var answers = FormSubmissionStep.FileAnswers(document.RootElement, form);
        Assert.Equal([(a, "idScan"), (b, "holders[1].mandate")], answers.Select(x => (x.UploadId, x.Path)));
        Assert.Equal(["idScan"], Check("""{ "idScan": "id.pdf" }""", form).Select(i => i.Field)); // not an upload reference
    }

    [Fact]
    public void A_file_field_never_takes_a_zip()
    {
        // ADR 0072: a ZIP is unpacked only by File upload and Email inbox, never kept as a form's file.
        using var config = JsonDocument.Parse("""{ "who": "staff", "fields": [ { "label": "Scans", "path": "scans", "type": "file", "accept": "ZIP, PDF" } ] }""");
        var problem = Assert.Single(FormSubmissionStep.Problems(config.RootElement));
        Assert.Equal("fields[0].accept", problem.Field);
        Assert.Contains("ZIP", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_form_has_at_most_ten_files()
    {
        var form = FieldsOf("""[ { "label": "Docs", "path": "docs", "type": "list" }, { "label": "File", "path": "file", "type": "file", "section": "docs" } ]""");
        var items = string.Join(", ", Enumerable.Range(0, FormSubmissionStep.MaxFiles + 1).Select(_ => $$"""{ "file": { "id": "{{Guid.NewGuid()}}" } }"""));

        Assert.Contains(Check($$"""{ "docs": [ {{items}} ] }""", form), i => i.Message.Contains("at most 10 files", StringComparison.Ordinal));
    }
}
