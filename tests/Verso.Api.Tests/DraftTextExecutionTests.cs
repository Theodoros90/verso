using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Draft text step in a real run (ADR 0030): only the listed facts are sent to the model, the draft is merged as { text } and goes straight to a Human
/// review, where a person edits it; the run continues with the person's text and the model is never asked again; a missing fact rejects the run without
/// calling the model; publishing audits the instructions and the facts' paths. The model is a <see cref="FakeAiExtract"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DraftTextExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeAiExtract _model = new() { DraftResult = FakeAiExtract.Answer("""{ "text": "Dear Kestrel Logistics Ltd, invoice INV-1001 is attached." }""") };
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Position(int x, int y) => new() { ["x"] = x, ["y"] = y };

    /// <summary>API trigger → draft (drafted → review; failed open) → review (field draft; approved → end, an If / else on draft.text containing "Kind regards").</summary>
    private static JsonObject Definition() => new()
    {
        ["nodes"] = new JsonArray(
            new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "API", ["position"] = Position(0, 80), ["config"] = new JsonObject { ["path"] = "/hooks/notes", ["auth"] = "none" } },
            new JsonObject
            {
                ["id"] = "draft", ["type"] = "ai-draft", ["title"] = "Draft the note", ["position"] = Position(260, 80),
                ["config"] = new JsonObject
                {
                    ["connection"] = "model-server", ["model"] = "qwen2.5:1.5b", ["instructions"] = "A two-sentence cover note for the invoice.",
                    ["facts"] = "customer = customer.name\ninvoice = invoice.number", ["maxWords"] = 60, ["resultName"] = "draft", ["timeoutSeconds"] = 30,
                },
            },
            new JsonObject
            {
                ["id"] = "review", ["type"] = "human-review", ["title"] = "Read the note", ["position"] = Position(520, 80),
                ["config"] = new JsonObject { ["field"] = "draft", ["reviewer"] = "operator", ["escalateAfter"] = "24h" },
            },
            new JsonObject
            {
                ["id"] = "end", ["type"] = "if-else", ["title"] = "Signed?", ["position"] = Position(780, 80),
                ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "draft.text", "op": "contains", "compare": "value", "value": "Kind regards" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
            }),
        ["edges"] = new JsonArray(
            JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "draft", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e2", "source": "draft", "sourcePort": "drafted", "target": "review", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e3", "source": "review", "sourcePort": "approved", "target": "end", "targetPort": "in" }""")),
    };

    private static JsonNode Data(bool withInvoice = true)
    {
        var data = JsonNode.Parse("""{ "customer": { "name": "Kestrel Logistics Ltd", "iban": "CY00 0000 SECRET" }, "invoice": { "number": "INV-1001" } }""")!;
        if (!withInvoice)
        {
            data.AsObject().Remove("invoice");
        }

        return data;
    }

    private Task RunEngineAsync(Guid id) => Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task The_draft_goes_to_a_person_who_edits_it_and_the_run_continues_with_their_text()
    {
        var key = await Kit.PublishDefinitionAsync(Definition());
        var id = await Kit.SubmitNewAsync(key, Data());
        await RunEngineAsync(id);

        var request = Assert.Single(_model.DraftRequests);
        Assert.Equal("A two-sentence cover note for the invoice.", request.Instructions);
        Assert.Equal([new DraftFact("customer", "Kestrel Logistics Ltd"), new DraftFact("invoice", "INV-1001")], request.Facts); // only the listed facts
        Assert.Equal(60, request.MaxWords);

        var waiting = await Kit.GetExecutionAsync(id);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());
        Assert.Equal("drafted", Step(waiting, "draft").GetProperty("outputPort").GetString());
        Assert.Equal("Dear Kestrel Logistics Ltd, invoice INV-1001 is attached.", Step(waiting, "review").GetProperty("result").GetProperty("values").GetProperty("text").GetString());

        using (var reviewer = fixture.Factory.CreateClientAs("dev.operator"))
        using (var decided = await reviewer.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/reviews/review", UriKind.Relative),
            new { decision = "approved", values = new { text = "Dear Kestrel Logistics Ltd, invoice INV-1001 is attached. Kind regards, Accounts" } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("yes", Step(done, "end").GetProperty("outputPort").GetString()); // the person's text reached the next step
        Assert.Single(_model.DraftRequests); // never asked again on resume
        Assert.DoesNotContain("SECRET", done.GetRawText(), StringComparison.Ordinal); // an unlisted value never left the data
    }

    [Fact]
    public async Task A_missing_fact_rejects_the_run_without_calling_the_model()
    {
        var key = await Kit.PublishDefinitionAsync(Definition());
        var id = await Kit.SubmitNewAsync(key, Data(withInvoice: false));

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.draft_invalid", done.GetProperty("failureCode").GetString());
        var issue = Assert.Single(Step(done, "draft").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("draft.fact_missing", issue.GetProperty("code").GetString());
        Assert.Empty(_model.DraftRequests);
    }

    [Fact]
    public async Task A_declined_draft_leaves_by_failed()
    {
        _model.DraftResult = AiExtractResult.Failure("ai.refused", retryable: false);
        var key = await Kit.PublishDefinitionAsync(Definition());
        var id = await Kit.SubmitNewAsync(key, Data());

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal(("Rejected", "data.draft_invalid"), (done.GetProperty("status").GetString(), done.GetProperty("failureCode").GetString()));
        var use = Assert.Single(_model.DraftRequests).Use!;
        Assert.Equal((AiUse.DraftText, id.ToString()), (use.Feature, use.EntityId));
        Assert.NotNull(use.WorkflowId);
    }

    [Fact]
    public async Task An_empty_answer_fails_the_run_as_a_bad_answer()
    {
        _model.DraftResult = FakeAiExtract.Answer("""{ "text": "   " }""");
        var key = await Kit.PublishDefinitionAsync(Definition());
        var id = await Kit.SubmitNewAsync(key, Data());

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("ai.bad_answer", done.GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task Publishing_audits_the_instructions_and_the_facts_paths()
    {
        var key = await Kit.PublishDefinitionAsync(Definition());

        var details = await Kit.WithDbAsync(async db =>
        {
            var workflowId = await db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
            return await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.EntityId == workflowId.ToString()).Select(a => a.Details ?? "").SingleAsync();
        });

        using var doc = JsonDocument.Parse(details);
        var entry = Assert.Single(doc.RootElement.GetProperty("aiDrafts").EnumerateArray());
        Assert.Equal("draft", entry.GetProperty("nodeId").GetString());
        Assert.Equal("A two-sentence cover note for the invoice.", entry.GetProperty("instructions").GetString());
        Assert.Equal(["customer.name", "invoice.number"], entry.GetProperty("facts").EnumerateArray().Select(f => f.GetProperty("path").GetString()));
    }
}
