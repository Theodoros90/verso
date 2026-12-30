using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>What the Run button of a workflow that starts with a Manual trigger asks for, and where the value goes.</summary>
public sealed class ManualRunStepTests
{
    private static string Definition(string triggerType, string config) => $$"""
        { "nodes": [
            { "id": "start", "type": "{{triggerType}}", "title": "Start", "position": { "x": 0, "y": 0 }, "config": {{config}} },
            { "id": "validate", "type": "validate", "title": "Validate", "position": { "x": 260, "y": 0 }, "config": {} } ],
          "edges": [ { "id": "e1", "source": "start", "sourcePort": "out", "target": "validate", "targetPort": "in" } ] }
        """;

    [Fact]
    public void A_manual_trigger_gives_its_question_and_value_field()
    {
        var run = ManualRunStep.Read(Definition("manual-trigger", """{ "ask": "Invoice number", "field": "invoice.number" }"""));

        Assert.Equal([new ManualRunDto("Invoice number", "invoice.number", "start", "Start")], run);
    }

    [Theory]
    [InlineData("""{ "ask": "Invoice number" }""", "Invoice number")]
    [InlineData("""{ "ask": "Invoice number", "field": "  " }""", "Invoice number")]
    [InlineData("""{ "who": "template-leads", "ask": "Invoice number" }""", "Invoice number")] // saved before the Run button
    public void The_value_goes_under_input_unless_a_field_is_set(string config, string ask) =>
        Assert.Equal([new ManualRunDto(ask, ManualRunStep.DefaultField, "start", "Start")], ManualRunStep.Read(Definition("manual-trigger", config)));

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{ "ask": "   " }""")]
    public void Without_a_question_nothing_is_asked(string config) =>
        Assert.Equal([new ManualRunDto(null, ManualRunStep.DefaultField, "start", "Start")], ManualRunStep.Read(Definition("manual-trigger", config)));

    [Fact]
    public void Another_start_step_has_no_run_button() =>
        Assert.Empty(ManualRunStep.Read(Definition("api-trigger", """{ "path": "/hooks/x", "auth": "none" }""")));

    [Fact]
    public void An_unreadable_definition_has_no_run_button() => Assert.Empty(ManualRunStep.Read("not json"));

    /// <summary>ADR 0055, ADR 0095: a Manual trigger may be one of several inputs, also of several Manual triggers; each names itself as the run's start.</summary>
    [Fact]
    public void Each_manual_trigger_among_several_inputs_gives_its_node_id_as_the_start()
    {
        const string definition = """
            { "nodes": [
                { "id": "api", "type": "api-trigger", "title": "API", "position": { "x": 0, "y": 0 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "by-hand", "type": "manual-trigger", "title": "By hand", "position": { "x": 0, "y": 200 }, "config": { "ask": "Number" } },
                { "id": "again", "type": "manual-trigger", "title": "Again", "position": { "x": 0, "y": 400 }, "config": {} },
                { "id": "validate", "type": "validate", "title": "Validate", "position": { "x": 260, "y": 0 }, "config": {} } ],
              "edges": [
                { "id": "e1", "source": "api", "sourcePort": "out", "target": "validate", "targetPort": "in" },
                { "id": "e2", "source": "by-hand", "sourcePort": "out", "target": "validate", "targetPort": "in" } ] }
            """;

        Assert.Equal(
            [new ManualRunDto("Number", ManualRunStep.DefaultField, "by-hand", "By hand"), new ManualRunDto(null, ManualRunStep.DefaultField, "again", "Again")],
            ManualRunStep.Read(definition));
    }
}
