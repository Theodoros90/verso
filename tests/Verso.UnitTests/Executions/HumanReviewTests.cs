using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>The rules of the Human review step (ADR 0029): which values can be reviewed, and how a reviewer's corrections are checked.</summary>
public sealed class HumanReviewTests
{
    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static JsonObject Shown() => JsonNode.Parse("""{ "invoiceNumber": "INV-1001", "total": 1250.5, "paid": false, "invoiceDate": null }""")!.AsObject();

    [Fact]
    public void Reviewable_takes_an_object_of_plain_values()
    {
        var (values, problem) = HumanReview.Reviewable(Json("""{ "extracted": { "invoiceNumber": "INV-1001", "total": 1250.5, "paid": false, "invoiceDate": null }, "other": 1 }"""), "extracted");

        Assert.Null(problem);
        Assert.Equal(["invoiceNumber", "total", "paid", "invoiceDate"], values!.Select(p => p.Key));
    }

    [Theory]
    [InlineData("""{ "other": 1 }""", "has no group of values under 'extracted'")]
    [InlineData("""{ "extracted": [1, 2] }""", "has no group of values")]
    [InlineData("""{ "extracted": {} }""", "is empty")]
    [InlineData("""{ "extracted": { "lines": [1] } }""", "'extracted.lines' is a list or a group")]
    [InlineData("""{ "extracted": { "customer": { "name": "x" } } }""", "'extracted.customer' is a list or a group")]
    public void Reviewable_refuses_what_a_person_cannot_review(string data, string expected)
    {
        var (values, problem) = HumanReview.Reviewable(Json(data), "extracted");

        Assert.Null(values);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Reviewable_shows_at_most_50_values()
    {
        var many = "{ \"x\": { " + string.Join(", ", Enumerable.Range(1, 51).Select(i => $"\"f{i}\": {i}")) + " } }";
        Assert.Contains("more than 50", HumanReview.Reviewable(Json(many), "x").Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Correct_applies_typed_corrections_and_lists_the_changed_fields()
    {
        var (corrected, changed, problems) = HumanReview.Correct(Shown(), Json("""{ "total": 1300, "invoiceNumber": " INV-1001 ", "invoiceDate": "2026-11-30", "paid": true }"""));

        Assert.Null(problems);
        Assert.Equal(1300, corrected!["total"]!.GetValue<decimal>());
        Assert.Equal("INV-1001", corrected["invoiceNumber"]!.GetValue<string>()); // trimmed: the same value, so not changed
        Assert.Equal("2026-11-30", corrected["invoiceDate"]!.GetValue<string>()); // shown empty: text accepted
        Assert.True(corrected["paid"]!.GetValue<bool>());
        Assert.Equal(["total", "invoiceDate", "paid"], changed);
    }

    [Fact]
    public void Correct_without_values_keeps_everything_and_a_null_empties_a_field()
    {
        var (kept, keptChanged, _) = HumanReview.Correct(Shown(), null);
        Assert.True(JsonNode.DeepEquals(Shown(), kept));
        Assert.Empty(keptChanged);

        var (emptied, changed, problems) = HumanReview.Correct(Shown(), Json("""{ "total": null }"""));
        Assert.Null(problems);
        Assert.Null(emptied!["total"]);
        Assert.Equal(["total"], changed);
    }

    [Fact]
    public void Correct_refuses_unknown_fields_and_wrong_types_naming_the_field_never_the_value()
    {
        var (corrected, _, problems) = HumanReview.Correct(Shown(), Json("""{ "total": "a lot", "paid": "yes", "invoiceNumber": 7, "iban": "CY00 SECRET" }"""));

        Assert.Null(corrected);
        Assert.Equal(["values.total", "values.paid", "values.invoiceNumber", "values.iban"], problems!.Keys);
        Assert.Equal("A number, or empty.", problems["values.total"][0]);
        Assert.Equal("Yes or no, or empty.", problems["values.paid"][0]);
        Assert.Equal("Text, or empty.", problems["values.invoiceNumber"][0]);
        Assert.Equal("This field was not part of the review.", problems["values.iban"][0]);
        Assert.DoesNotContain(problems.Values.SelectMany(v => v), m => m.Contains("SECRET", StringComparison.Ordinal) || m.Contains("a lot", StringComparison.Ordinal));
    }

    // ---- Lists of rows (ADR 0067) ----

    private static JsonObject ShownWithList() => JsonNode.Parse("""
        { "iban": "CY17002001280000001200527600",
          "lines": [ { "description": "Account fee", "amount": 12.5 }, { "description": "Wire transfer", "amount": null } ] }
        """)!.AsObject();

    [Fact]
    public void Reviewable_takes_a_list_of_rows_of_plain_values_as_one_value()
    {
        var (values, problem) = HumanReview.Reviewable(Json("""{ "extracted": { "iban": "x", "lines": [ { "description": "Account fee", "amount": 12.5 }, { "description": null, "amount": 3 } ], "empty": [] } }"""), "extracted");

        Assert.Null(problem);
        Assert.Equal(["iban", "lines", "empty"], values!.Select(p => p.Key));
        Assert.Equal(2, values!["lines"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("""{ "extracted": { "lines": [ { "a": [1] } ] } }""", "'extracted.lines' is a list or a group")]
    [InlineData("""{ "extracted": { "lines": [ { "a": 1 }, 2 ] } }""", "'extracted.lines' is a list or a group")]
    public void Reviewable_refuses_a_list_whose_rows_are_not_plain(string data, string expected) =>
        Assert.Contains(expected, HumanReview.Reviewable(Json(data), "extracted").Problem, StringComparison.Ordinal);

    [Fact]
    public void Reviewable_limits_rows_and_cells_per_row()
    {
        var rows = string.Join(',', Enumerable.Range(0, HumanReview.MaxRows + 1).Select(_ => """{ "a": 1 }"""));
        Assert.Contains($"more than {HumanReview.MaxRows} rows", HumanReview.Reviewable(Json($$"""{ "x": { "lines": [{{rows}}] } }"""), "x").Problem, StringComparison.Ordinal);

        var cells = string.Join(", ", Enumerable.Range(0, HumanReview.MaxColumns + 1).Select(i => $"\"c{i}\": 1"));
        Assert.Contains($"more than {HumanReview.MaxColumns} values", HumanReview.Reviewable(Json($$"""{ "x": { "lines": [ { {{cells}} } ] } }"""), "x").Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Correct_applies_cell_corrections_to_a_list_and_names_the_changed_cells()
    {
        var (corrected, changed, problems) = HumanReview.Correct(ShownWithList(), Json("""
            { "lines": [ { "amount": 12.5 }, { "description": "Wire transfer", "amount": 24 } ] }
            """));

        Assert.Null(problems);
        Assert.Equal("""[{"description":"Account fee","amount":12.5},{"description":"Wire transfer","amount":24}]""", corrected!["lines"]!.ToJsonString());
        Assert.Equal(["lines[1].amount"], changed);
    }

    [Fact]
    public void Correct_refuses_a_list_with_other_rows_unknown_cells_or_wrong_types()
    {
        Assert.Equal("Send the same 2 rows that were shown.", HumanReview.Correct(ShownWithList(), Json("""{ "lines": [ { "amount": 1 } ] }""")).Problems!["values.lines"][0]);
        Assert.Equal("Send the same 2 rows that were shown.", HumanReview.Correct(ShownWithList(), Json("""{ "lines": "x" }""")).Problems!["values.lines"][0]);

        var (corrected, _, problems) = HumanReview.Correct(ShownWithList(), Json("""
            { "lines": [ { "amount": "a lot", "secret": "CY00" }, 7 ] }
            """));
        Assert.Null(corrected);
        Assert.Equal(["values.lines[0].amount", "values.lines[0].secret", "values.lines[1]"], problems!.Keys);
        Assert.Equal("A number, or empty.", problems["values.lines[0].amount"][0]);
        Assert.Equal("This column was not part of the review.", problems["values.lines[0].secret"][0]);
        Assert.Equal("Send a row as an object of column names and values.", problems["values.lines[1]"][0]);
    }

    [Fact]
    public void Correct_limits_text_and_refuses_a_non_object()
    {
        Assert.Equal("At most 1000 characters.", HumanReview.Correct(Shown(), Json($$"""{ "invoiceNumber": "{{new string('x', 1001)}}" }""")).Problems!["values.invoiceNumber"][0]);
        Assert.Contains("values", HumanReview.Correct(Shown(), Json("[1]")).Problems!.Keys);
    }
}
