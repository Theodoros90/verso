using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Run AI prompt step in a real run (ADR 0089): only the named values are sent, the checked answer goes to a person or, for fixed choices, straight on,
/// and the model is never asked twice. The model is a <see cref="FakeAiExtract"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class AiPromptExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeAiExtract _model = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Node(string id, string type, JsonNode config) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    private static JsonObject Edge(string source, string port, string target) =>
        new() { ["id"] = $"{source}-{port}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>API → ask → (review →) end, an If / else on answer.urgency = high. With a review both outputs go to it.</summary>
    private static JsonObject Definition(bool review)
    {
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/notes", ["auth"] = "none" }),
            Node("ask", "ai-prompt", new JsonObject
            {
                ["connection"] = "model-server", ["model"] = "qwen2.5:3b", ["prompt"] = "Rate {{note}} from {{customer.name}}.", ["source"] = "none", ["attachment"] = 1,
                ["answer"] = "urgency: choice(low, high) required" + (review ? "\nsummary: text" : ""), ["review"] = review ? "always" : "not-needed", ["resultName"] = "answer", ["timeoutSeconds"] = 30,
            }),
            Node("end", "if-else", JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "answer.urgency", "op": "equals", "compare": "value", "value": "high" } ], "yesLabel": "Yes", "noLabel": "No" }""")!));
        var edges = new JsonArray(Edge("trigger", "out", "ask"));
        if (review)
        {
            nodes.Add(Node("review", "human-review", new JsonObject { ["field"] = "answer", ["reviewer"] = "operator", ["escalateAfter"] = "24h" }));
            edges.Add(Edge("ask", "answered", "review"));
            edges.Add(Edge("ask", "needs-review", "review"));
            edges.Add(Edge("review", "approved", "end"));
        }
        else
        {
            edges.Add(Edge("ask", "answered", "end"));
        }

        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private async Task<JsonElement> RunAsync(bool review, string data = """{ "note": "Please hurry", "customer": { "name": "Kestrel", "iban": "SECRET" } }""")
    {
        var key = await Kit.PublishDefinitionAsync(Definition(review));
        var id = await Kit.SubmitNewAsync(key, JsonNode.Parse(data)!);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement Step(JsonElement execution, string nodeId) => execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private static (string?, string?) State(JsonElement execution) => (execution.GetProperty("status").GetString(), execution.GetProperty("failureCode").GetString());

    [Fact]
    public async Task An_incomplete_answer_goes_to_a_person_and_the_run_continues_with_their_values()
    {
        _model.PromptResult = FakeAiExtract.Answer("""{ "urgency": "SOMETHING ELSE", "summary": "The customer is in a hurry." }""");
        var waiting = await RunAsync(review: true);

        var request = Assert.Single(_model.PromptRequests);
        Assert.Equal([new PromptValue("note", "\"Please hurry\""), new PromptValue("customer.name", "\"Kestrel\"")], request.Values);
        Assert.Null(request.DocumentText);
        Assert.Equal(AiUse.RunPrompt, request.Use!.Feature);
        Assert.NotNull(request.Use.WorkflowId);

        Assert.Equal("AwaitingApproval", State(waiting).Item1);
        Assert.Equal("needs-review", Step(waiting, "ask").GetProperty("outputPort").GetString());
        Assert.DoesNotContain("SOMETHING ELSE", waiting.GetRawText(), StringComparison.Ordinal);

        var id = waiting.GetProperty("id").GetGuid();
        using (var reviewer = fixture.Factory.CreateClientAs("dev.operator"))
        using (var decided = await reviewer.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/reviews/review", UriKind.Relative), new { decision = "approved", values = new { urgency = "high" } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);
        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", State(done).Item1);
        Assert.Equal("yes", Step(done, "end").GetProperty("outputPort").GetString());
        Assert.Equal("The customer is in a hurry.", Step(done, "review").GetProperty("result").GetProperty("values").GetProperty("summary").GetString()); // the kept answer, merged again
        Assert.Single(_model.PromptRequests);
    }

    [Fact]
    public async Task A_fixed_choice_can_go_straight_on()
    {
        _model.PromptResult = FakeAiExtract.Answer("""{ "urgency": "HIGH" }""");
        var done = await RunAsync(review: false);
        Assert.Equal("Succeeded", State(done).Item1);
        Assert.Equal("yes", Step(done, "end").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task An_unconnected_doubtful_answer_rejects_the_run()
    {
        _model.PromptResult = FakeAiExtract.Answer("""{ "urgency": null }""");
        Assert.Equal(("Rejected", "data.prompt_needs_review"), State(await RunAsync(review: false)));
    }

    [Fact]
    public async Task A_missing_value_rejects_the_run_and_sends_nothing()
    {
        var done = await RunAsync(review: false, """{ "note": "Please hurry" }""");
        Assert.Equal(("Rejected", "data.prompt_invalid"), State(done));
        Assert.Equal("customer.name", Assert.Single(Step(done, "ask").GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("field").GetString());
        Assert.Empty(_model.PromptRequests);
    }

    [Fact]
    public async Task A_refusal_leaves_by_failed_and_a_setup_fault_fails_the_run()
    {
        _model.PromptResult = AiExtractResult.Failure("ai.refused", retryable: false);
        Assert.Equal(("Rejected", "data.prompt_invalid"), State(await RunAsync(review: false)));
        _model.PromptResult = AiExtractResult.Failure("ai.use_not_allowed", retryable: false);
        Assert.Equal(("Failed", "ai.use_not_allowed"), State(await RunAsync(review: false)));
    }

    [Fact]
    public async Task Publishing_audits_the_prompt_its_fields_and_the_review()
    {
        var key = await Kit.PublishDefinitionAsync(Definition(review: false));
        var details = await Kit.WithDbAsync(async db =>
        {
            var workflowId = await db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
            return await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.EntityId == workflowId.ToString()).Select(a => a.Details ?? "").SingleAsync();
        });

        var entry = Assert.Single(JsonNode.Parse(details)!["aiPrompts"]!.AsArray())!;
        Assert.Equal("Rate {{note}} from {{customer.name}}.", entry["prompt"]!.GetValue<string>());
        Assert.Equal("""["note","customer.name"]""", entry["paths"]!.ToJsonString());
        Assert.Equal("not-needed", entry["review"]!.GetValue<string>());
    }
}
