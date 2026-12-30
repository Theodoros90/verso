using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The form the Fill in form… dialog shows for a workflow that starts with a Form submission step (ADR 0043).</summary>
public sealed class FormRunStepTests
{
    private static string Definition(string triggerType, string config) => $$"""
        { "nodes": [
            { "id": "start", "type": "{{triggerType}}", "title": "Start", "position": { "x": 0, "y": 0 }, "config": {{config}} },
            { "id": "validate", "type": "validate", "title": "Validate", "position": { "x": 260, "y": 0 }, "config": {} } ],
          "edges": [ { "id": "e1", "source": "start", "sourcePort": "out", "target": "validate", "targetPort": "in" } ] }
        """;

    [Fact]
    public void A_staff_form_gives_its_name_and_fields()
    {
        var form = Assert.Single(FormRunStep.ReadStaff(Definition("form-submission", """
            { "name": " Agreement request ", "access": "staff", "fields": [
              { "label": "Customer ID", "path": "customer.id", "type": "text", "required": true },
              { "label": "Document type", "path": "documentType", "type": "choice", "options": " Agreement, ,Letter ", "required": false } ] }
            """)));

        Assert.Equal("Agreement request", form.Name);
        Assert.Equal(2, form.Fields.Count);
        Assert.Equal(("Customer ID", "customer.id", "text", true), (form.Fields[0].Label, form.Fields[0].Path, form.Fields[0].Type, form.Fields[0].Required));
        Assert.Empty(form.Fields[0].Options);
        Assert.Equal(["Agreement", "Letter"], form.Fields[1].Options);
        Assert.False(form.Fields[1].Required);
    }

    [Theory]
    [InlineData("""{ "name": "Agreement request", "access": "staff", "sample": "{}" }""")] // saved before ADR 0043: no form
    [InlineData("""{ "name": "Agreement request", "access": "staff", "fields": [] }""")]
    [InlineData("""{ "name": "Agreement request", "access": "portal-customers", "fields": [ { "label": "A", "path": "a", "type": "text" } ] }""")] // no public form
    [InlineData("""{ "name": "Agreement request", "access": "staff", "fields": [ { "label": "A", "path": "a", "type": "text" }, { "label": "B", "path": "a.b", "type": "text" } ] }""")] // overlapping paths
    [InlineData("""{ "name": "Agreement request", "access": "staff", "fields": [ { "label": "A", "path": "a", "type": "choice", "options": "" } ] }""")] // a choice without choices
    public void No_form_is_offered_unless_the_step_has_fields_that_can_be_filled_in(string config) =>
        Assert.Empty(FormRunStep.ReadStaff(Definition("form-submission", config)));

    [Fact]
    public void Another_start_step_has_no_form() =>
        Assert.Empty(FormRunStep.ReadStaff(Definition("manual-trigger", """{ "ask": "Invoice number" }""")));

    [Fact]
    public void An_unreadable_definition_has_no_form() => Assert.Empty(FormRunStep.ReadStaff("not json"));
}
