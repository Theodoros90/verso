using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// Check data with AI in a real run (ADR 0091): the exact rules and the model's findings go to a person together, nothing is changed without them, and the model
/// is never asked twice. The model is a <see cref="FakeAiExtract"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class AiCheckExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Good = """{ "invoice": { "number": "INV-1", "date": "2026-11-02", "dueDate": "2026-12-02" }, "customer": { "iban": "SECRET" } }""";
    private const string Late = """{ "invoice": { "number": "INV-1", "date": "2026-11-02", "dueDate": "2026-10-02" }, "customer": { "iban": "SECRET" } }""";
    private const string Explained = "The number looks like a test number.";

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

    private static JsonNode If(string field, string value) => JsonNode.Parse(
        $$"""{ "conditions": [ { "join": "and", "field": "{{field}}", "op": "equals", "compare": "value", "value": "{{value}}" } ], "yesLabel": "Yes", "noLabel": "No" }""")!;

    /// <summary>API → check; clean → is the outcome 'clean'?; issues → review of the invoice → is the due date the corrected one?</summary>
    private static JsonObject Definition() => new()
    {
        ["nodes"] = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/check", ["auth"] = "none" }),
            Node("check", "ai-check", new JsonObject
            {
                ["connection"] = "model-server", ["model"] = "qwen2.5:3b", ["data"] = new JsonArray("invoice", "totals"), ["rules"] = "invoice.dueDate >= invoice.date",
                ["lookMissing"] = true, ["lookInconsistent"] = true, ["lookImplausible"] = false, ["instructions"] = "Totals may be missing.", ["resultName"] = "check", ["timeoutSeconds"] = 30,
            }),
            Node("passed", "if-else", If("check.outcome", "clean")),
            Node("review", "human-review", new JsonObject { ["field"] = "invoice", ["reviewer"] = "operator", ["escalateAfter"] = "24h" }),
            Node("corrected", "if-else", If("invoice.dueDate", "2026-12-02")),
            Node("kept", "if-else", If("check.count", "2"))),
        ["edges"] = new JsonArray(
            Edge("trigger", "out", "check"), Edge("check", "clean", "passed"), Edge("check", "issues", "review"), Edge("review", "approved", "corrected"), Edge("corrected", "yes", "kept")),
    };

    private async Task<JsonElement> RunAsync(string data)
    {
        var id = await Kit.SubmitNewAsync(await Kit.PublishDefinitionAsync(Definition()), JsonNode.Parse(data)!);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement Step(JsonElement execution, string nodeId) => execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private static (string?, string?) State(JsonElement execution) => (execution.GetProperty("status").GetString(), execution.GetProperty("failureCode").GetString());

    private static AiExtractResult OneFinding() => FakeAiExtract.Answer($$"""{ "findings": [ { "field": "invoice.number", "otherField": null, "kind": "inconsistent", "explanation": "{{Explained}}" } ] }""");

    [Fact]
    public async Task Problems_go_to_a_person_who_corrects_them_and_the_model_is_asked_once()
    {
        _model.CheckResult = OneFinding();
        var waiting = await RunAsync(Late);

        var request = Assert.Single(_model.CheckRequests);
        Assert.Equal(["invoice", "totals"], request.Values.Select(v => v.Path));
        Assert.Equal("", request.Values[1].Json); // no totals: said, not failed
        Assert.Equal(["missing", "inconsistent"], request.Kinds);
        Assert.Equal("invoice.dueDate", Assert.Single(request.Found).Field);
        Assert.Equal(AiUse.CheckData, request.Use!.Feature);
        Assert.DoesNotContain(request.Values, v => v.Json.Contains("SECRET", StringComparison.Ordinal));

        Assert.Equal("AwaitingApproval", State(waiting).Item1);
        Assert.Equal("issues", Step(waiting, "check").GetProperty("outputPort").GetString());
        var shown = Step(waiting, "review").GetProperty("result").GetProperty("findings").EnumerateArray().ToList();
        Assert.Equal([("invoice.dueDate", "rule"), ("invoice.number", "model")], shown.Select(f => (f.GetProperty("field").GetString(), f.GetProperty("source").GetString())));
        Assert.True(shown[1].GetProperty("fieldKnown").GetBoolean());

        var id = waiting.GetProperty("id").GetGuid();
        using (var reviewer = fixture.Factory.CreateClientAs("dev.operator"))
        using (var decided = await reviewer.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/reviews/review", UriKind.Relative), new { decision = "approved", values = new { dueDate = "2026-12-02" } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);
        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", State(done).Item1);
        Assert.Equal("yes", Step(done, "corrected").GetProperty("outputPort").GetString());
        Assert.Equal("yes", Step(done, "kept").GetProperty("outputPort").GetString()); // { outcome, count } again after the resume
        Assert.Single(_model.CheckRequests);

        var audits = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString()).Select(a => a.Details ?? "").ToListAsync());
        Assert.DoesNotContain(audits, a => a.Contains(Explained, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_found_goes_on_without_a_person()
    {
        var done = await RunAsync(Good);
        Assert.Equal("Succeeded", State(done).Item1);
        Assert.Equal("clean", Step(done, "check").GetProperty("outputPort").GetString());
        Assert.Equal("yes", Step(done, "passed").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task A_failed_rule_is_a_problem_even_when_the_model_finds_nothing() =>
        Assert.Equal("issues", Step(await RunAsync(Late), "check").GetProperty("outputPort").GetString());

    [Theory]
    [InlineData("""{ "findings": null }""")]
    [InlineData("""{ "invoice": "fine" }""")]
    public async Task An_unreadable_answer_fails_the_run_and_is_never_clean(string answer)
    {
        _model.CheckResult = FakeAiExtract.Answer(answer);
        Assert.Equal(("Failed", "ai.bad_answer"), State(await RunAsync(Good)));
    }

    [Fact]
    public async Task No_data_a_refusal_and_a_setup_fault_end_the_run()
    {
        Assert.Equal(("Rejected", "data.check_invalid"), State(await RunAsync("""{ "customer": { "name": "Kestrel" } }""")));
        Assert.Empty(_model.CheckRequests);
        _model.CheckResult = AiExtractResult.Failure("ai.refused", retryable: false);
        Assert.Equal(("Rejected", "data.check_invalid"), State(await RunAsync(Good)));
        _model.CheckResult = AiExtractResult.Failure("ai.use_not_allowed", retryable: false);
        Assert.Equal(("Failed", "ai.use_not_allowed"), State(await RunAsync(Good)));
    }

    [Fact]
    public async Task Publishing_audits_the_paths_the_rules_and_the_notes()
    {
        var key = await Kit.PublishDefinitionAsync(Definition());
        var details = await Kit.WithDbAsync(async db =>
        {
            var workflowId = await db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
            return await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.EntityId == workflowId.ToString()).Select(a => a.Details ?? "").SingleAsync();
        });

        var entry = JsonSerializer.Deserialize<JsonElement>(details).GetProperty("aiChecks").EnumerateArray().Single();
        Assert.Equal(["invoice", "totals"], entry.GetProperty("paths").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("invoice.dueDate >= invoice.date", entry.GetProperty("rules")[0].GetString());
        Assert.Equal(["missing", "inconsistent"], entry.GetProperty("looksFor").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("Totals may be missing.", entry.GetProperty("instructions").GetString());
    }
}
