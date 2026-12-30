using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// Redact data in a real run (ADR 0094): later steps get the masked copy, a person checks what a model did, the model is asked once, and neither the originals nor
/// what was found is in the step's result, the events or the audit. The model is a <see cref="FakeAiExtract"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class RedactDataExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Text = "Maria Georgiou and her brother Petros ask for a refund to CY17 0020 0128 0000 0012 0052 7600.";
    private const string ByRules = "[name] and her brother Petros ask for a refund to [iban].";
    private const string Masked = "[name] and her brother [name] ask for a refund to [iban].";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeAiExtract _model = new() { RedactResult = FakeAiExtract.Answer("""{ "findings": [ { "text": "Petros", "kind": "name" } ] }""") };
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

    private static JsonNode If(string value) => JsonNode.Parse(
        $$"""{ "conditions": [ { "join": "and", "field": "redacted.text", "op": "equals", "compare": "value", "value": {{JsonSerializer.Serialize(value)}} } ], "yesLabel": "Yes", "noLabel": "No" }""")!;

    /// <summary>API → redact (→ review of the copy, with a model) → is the copy exactly the expected text?</summary>
    private static JsonObject Definition(bool model, string expected)
    {
        var redact = Node("redact", "redact-data", new JsonObject
        {
            ["values"] = "text = complaint.text", ["known"] = new JsonArray("customer.name", "customer.gone"), ["patterns"] = "", ["useModel"] = model, ["connection"] = model ? "model-server" : "",
            ["model"] = model ? "qwen2.5:3b" : "", ["instructions"] = "", ["review"] = "always", ["style"] = "label", ["resultName"] = "redacted", ["timeoutSeconds"] = 30,
        });
        JsonObject Review(string id) => Node(id, "human-review", new JsonObject { ["field"] = "redacted", ["reviewer"] = "operator", ["escalateAfter"] = "24h" });
        return model
            ? new()
            {
                ["nodes"] = new JsonArray(Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/redact", ["auth"] = "none" }), redact, Review("review"), Review("unsure"), Node("same", "if-else", If(expected))),
                ["edges"] = new JsonArray(Edge("trigger", "out", "redact"), Edge("redact", "done", "review"), Edge("redact", "needs-review", "unsure"), Edge("review", "approved", "same"), Edge("unsure", "approved", "same")),
            }
            : new()
            {
                ["nodes"] = new JsonArray(Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/redact", ["auth"] = "none" }), redact, Node("same", "if-else", If(expected))),
                ["edges"] = new JsonArray(Edge("trigger", "out", "redact"), Edge("redact", "done", "same")),
            };
    }

    private async Task<JsonElement> RunAsync(JsonObject definition, string text = Text)
    {
        var data = new JsonObject { ["customer"] = new JsonObject { ["name"] = "Maria Georgiou" }, ["complaint"] = text.Length == 0 ? new JsonObject() : new JsonObject { ["text"] = text } };
        var id = await Kit.SubmitNewAsync(await Kit.PublishDefinitionAsync(definition), data);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement Step(JsonElement execution, string nodeId) => execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private static (string?, string?) State(JsonElement execution) => (execution.GetProperty("status").GetString(), execution.GetProperty("failureCode").GetString());

    [Fact]
    public async Task Rules_alone_mask_without_a_model_or_a_person_and_the_copy_is_not_returned()
    {
        var done = await RunAsync(Definition(model: false, ByRules));
        Assert.Equal("Succeeded", State(done).Item1);
        Assert.Equal("yes", Step(done, "same").GetProperty("outputPort").GetString());
        Assert.Empty(_model.RedactRequests);
        var result = Step(done, "redact").GetProperty("result");
        Assert.Equal("""[{"kind":"iban","count":1},{"kind":"name","count":1}]""", result.GetProperty("hidden").GetRawText());
        Assert.Equal("customer.gone", Assert.Single(result.GetProperty("unused").EnumerateArray()).GetString());
        Assert.False(result.TryGetProperty("masked", out _));
        Assert.DoesNotContain("refund", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_person_checks_the_models_copy_and_the_model_is_asked_once()
    {
        const string corrected = "[name] and her brother [name] ask for a refund.";
        var waiting = await RunAsync(Definition(model: true, corrected));
        Assert.Equal("AwaitingApproval", State(waiting).Item1);
        Assert.Equal(Masked, Step(waiting, "review").GetProperty("result").GetProperty("values").GetProperty("text").GetString());
        var request = Assert.Single(_model.RedactRequests);
        Assert.Equal(JsonSerializer.Serialize(ByRules), Assert.Single(request.Values).Json); // the rules' masks are already in it
        Assert.Equal(AiUse.RedactData, request.Use!.Feature);

        var id = waiting.GetProperty("id").GetGuid();
        using (var reviewer = fixture.Factory.CreateClientAs("dev.operator"))
        using (var decided = await reviewer.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/reviews/review", UriKind.Relative), new { decision = "approved", values = new { text = corrected } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);
        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", State(done).Item1);
        Assert.Equal("yes", Step(done, "same").GetProperty("outputPort").GetString());
        Assert.Single(_model.RedactRequests);

        // Neither the originals nor the model's finding are kept anywhere but in the run's input.
        var kept = await Kit.WithDbAsync(async db => string.Join('\n',
            [.. await db.AuditEntries.Where(a => a.EntityId == id.ToString()).Select(a => a.Details ?? "").ToListAsync(),
             .. await db.ExecutionEvents.Where(e => e.ExecutionId == id).Select(e => e.Data ?? "").ToListAsync(),
             .. (await db.Executions.Include(e => e.Steps).SingleAsync(e => e.Id == id)).Steps.Select(s => s.Result ?? "")]));
        Assert.DoesNotContain("Petros", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("Georgiou", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("0020", kept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_Verso_cant_find_goes_to_the_other_review()
    {
        _model.RedactResult = FakeAiExtract.Answer("""{ "findings": [ { "text": "Petros", "kind": "name" }, { "text": "Peter", "kind": "name" } ] }""");
        var waiting = await RunAsync(Definition(model: true, Masked));
        Assert.Equal("needs-review", Step(waiting, "redact").GetProperty("outputPort").GetString());
        Assert.Equal(1, Step(waiting, "redact").GetProperty("result").GetProperty("notFound").GetInt32());
        Assert.Equal("Waiting", Step(waiting, "unsure").GetProperty("status").GetString());
        Assert.DoesNotContain("Peter\"", waiting.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_incomplete_answer_never_passes_the_rules_copy_on()
    {
        _model.RedactResult = FakeAiExtract.Answer("""{ "findings": null }""");
        var failed = await RunAsync(Definition(model: true, Masked));
        Assert.Equal(("Failed", "ai.bad_answer"), State(failed));
        _model.RedactResult = AiExtractResult.Failure("redact.cloud_not_allowed", retryable: false);
        Assert.Equal(("Failed", "redact.cloud_not_allowed"), State(await RunAsync(Definition(model: true, Masked))));
    }

    [Fact]
    public async Task No_value_a_refusal_and_too_many_findings_end_the_run_as_rejected()
    {
        Assert.Equal(("Rejected", "data.redact_invalid"), State(await RunAsync(Definition(model: true, Masked), text: "")));
        Assert.Empty(_model.RedactRequests);
        _model.RedactResult = AiExtractResult.Failure("ai.refused", retryable: false);
        Assert.Equal(("Rejected", "data.redact_invalid"), State(await RunAsync(Definition(model: true, Masked))));
        _model.RedactResult = FakeAiExtract.Answer(JsonSerializer.Serialize(new { findings = Enumerable.Range(0, 201).Select(i => new { text = $"Name{i}", kind = "name" }) }));
        var many = await RunAsync(Definition(model: true, Masked));
        Assert.Equal(("Rejected", "data.redact_invalid"), State(many));
        Assert.Equal("redact.too_many", Step(many, "redact").GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Publishing_audits_the_paths_and_the_rules()
    {
        var key = await Kit.PublishDefinitionAsync(Definition(model: true, Masked));
        var details = await Kit.WithDbAsync(async db =>
        {
            var workflowId = await db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
            return await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.EntityId == workflowId.ToString()).Select(a => a.Details ?? "").SingleAsync();
        });

        var entry = JsonSerializer.Deserialize<JsonElement>(details).GetProperty("redactions").EnumerateArray().Single();
        Assert.Equal("complaint.text", entry.GetProperty("paths")[0].GetString());
        Assert.Equal("customer.name", entry.GetProperty("known")[0].GetString());
        Assert.Equal(["iban", "card number", "email", "number"], entry.GetProperty("finds").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(("model-server", "qwen2.5:3b", "always"), (entry.GetProperty("connection").GetString(), entry.GetProperty("model").GetString(), entry.GetProperty("review").GetString()));
    }
}
