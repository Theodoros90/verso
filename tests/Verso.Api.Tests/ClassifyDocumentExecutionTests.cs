using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Application.Uploads;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Classify document step in a real run (engine side, ADR 0028): the uploaded file is read, the model's category picks the output the run continues down,
/// an answer that is not on the list is 'unsure' (Rejected when unconnected; an Approval when connected, resumed without asking the model again), an
/// unreadable file fails the step without calling the model, and the category is merged as { category } under the result name. The model is a
/// <see cref="FakeAiExtract"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ClassifyDocumentExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Categories = "invoice: a supplier invoice asking for payment\nstatement: an account statement\nother: anything else";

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

    private sealed class Operator : ICurrentUser
    {
        public string Id => "synthetic.operator";
        public string Name => "Synthetic Operator";
        public IReadOnlyCollection<string> Roles => [Verso.Application.Roles.Operator];
    }

    private static JsonObject Position(int x, int y) => new() { ["x"] = x, ["y"] = y };

    /// <summary>
    /// File upload → classify; 'invoice' → an If / else "inv", 'statement' → an If / else "stm" (both end the run as Succeeded); 'other' left open; with
    /// review, 'unsure' → an Approval → approved → "inv".
    /// </summary>
    private static JsonObject Definition(bool review = false)
    {
        static JsonObject End(string id) => new()
        {
            ["id"] = id, ["type"] = "if-else", ["title"] = id, ["position"] = Position(520, id == "inv" ? 0 : 160),
            ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "classification.category", "op": "is-not-empty", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
        };

        var nodes = new JsonArray(
            new JsonObject
            {
                ["id"] = "trigger", ["type"] = "file-upload", ["title"] = "File upload", ["position"] = Position(0, 80),
                ["config"] = new JsonObject { ["accept"] = "PDF, TXT", ["maxSize"] = "1mb", ["who"] = "staff" },
            },
            new JsonObject
            {
                ["id"] = "classify", ["type"] = "ai-classify", ["title"] = "Classify", ["position"] = Position(260, 80),
                ["config"] = new JsonObject
                {
                    ["connection"] = "model-server", ["model"] = "qwen2.5:1.5b", ["source"] = "upload", ["attachment"] = 1, ["categories"] = Categories,
                    ["resultName"] = "classification", ["timeoutSeconds"] = 30,
                },
            },
            End("inv"), End("stm"));
        var edges = new JsonArray(
            JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "classify", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e2", "source": "classify", "sourcePort": "invoice", "target": "inv", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e3", "source": "classify", "sourcePort": "statement", "target": "stm", "targetPort": "in" }"""));
        if (review)
        {
            nodes.Add(new JsonObject
            {
                ["id"] = "approve", ["type"] = "approval", ["title"] = "Sort it by hand", ["position"] = Position(260, 240),
                ["config"] = new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" },
            });
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "classify", "sourcePort": "unsure", "target": "approve", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e5", "source": "approve", "sourcePort": "approved", "target": "inv", "targetPort": "in" }"""));
        }

        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private async Task<Guid> UploadAsync(string key, string fileName, byte[] content)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        var user = new Operator();
        var service = new UploadService(db, new ExecutionService(db, _jobs, user, TimeProvider.System, NullLogger<ExecutionService>.Instance),
            user, TimeProvider.System, Options.Create(new UploadOptions()), NullLogger<UploadService>.Instance);
        var result = await service.AcceptAsync(key, fileName, content, null, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value!.Execution.ExecutionId;
    }

    private Task RunEngineAsync(Guid id) => Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model);

    private async Task<(Guid Id, JsonElement Done)> UploadAndRunAsync(string text, bool review = false)
    {
        var key = await Kit.PublishDefinitionAsync(Definition(review));
        var id = await UploadAsync(key, "document.txt", Encoding.UTF8.GetBytes(text));
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement? Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("nodeId").GetString() == nodeId).Cast<JsonElement?>().FirstOrDefault();

    [Fact]
    public void The_fake_answers_invoice_by_default() =>
        Assert.Equal("invoice", _model.ClassifyResult.Answer!.Value.GetProperty("category").GetString());

    [Theory]
    [InlineData("invoice", "inv")]
    [InlineData("statement", "stm")]
    public async Task The_run_continues_down_the_output_of_the_chosen_category(string category, string next)
    {
        _model.ClassifyResult = FakeAiExtract.Answer($$"""{ "category": "{{category}}" }""");

        var (_, done) = await UploadAndRunAsync("Synthetic Supplier Ltd\nInvoice INV-1001\nTotal 1,250.00");

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_model.ClassifyRequests);
        Assert.Equal(["invoice", "statement", "other"], request.Categories.Select(c => c.Key));
        Assert.Contains("Invoice INV-1001", request.DocumentText, StringComparison.Ordinal);
        var step = Step(done, "classify")!.Value;
        Assert.Equal(category, step.GetProperty("outputPort").GetString());
        Assert.Equal(category, step.GetProperty("result").GetProperty("category").GetString());
        Assert.Equal("yes", Step(done, next)!.Value.GetProperty("outputPort").GetString()); // the next step saw classification.category
        Assert.DoesNotContain("Synthetic Supplier", step.GetProperty("result").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_category_whose_output_is_not_connected_ends_the_run_there_as_succeeded()
    {
        _model.ClassifyResult = FakeAiExtract.Answer("""{ "category": "other" }""");

        var (_, done) = await UploadAndRunAsync("A letter about nothing in particular.");

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("other", Step(done, "classify")!.Value.GetProperty("outputPort").GetString());
    }

    [Theory]
    [InlineData("""{ "category": "unsure" }""")]
    [InlineData("""{ "category": "contract" }""")]
    public async Task Unsure_or_an_unlisted_answer_rejects_the_run_when_unconnected(string answer)
    {
        _model.ClassifyResult = FakeAiExtract.Answer(answer);

        var (_, done) = await UploadAndRunAsync("Some document.");

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.classify_unsure", done.GetProperty("failureCode").GetString());
        Assert.Equal("unsure", Step(done, "classify")!.Value.GetProperty("outputPort").GetString());
        Assert.DoesNotContain("contract", done.GetRawText(), StringComparison.Ordinal); // the model's unlisted word is never kept
    }

    [Fact]
    public async Task Unsure_to_an_approval_resumes_without_asking_the_model_again()
    {
        _model.ClassifyResult = FakeAiExtract.Answer("""{ "category": "unsure" }""");
        var (id, waiting) = await UploadAndRunAsync("Some document.", review: true);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());

        _model.ClassifyResult = FakeAiExtract.Answer("""{ "category": "statement" }""");
        using (var approver = fixture.Factory.CreateClientAs("dev.operator"))
        using (var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = "an invoice" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Single(_model.ClassifyRequests);
        Assert.Equal("yes", Step(done, "inv")!.Value.GetProperty("outputPort").GetString()); // classification.category ("unsure") was restored
    }

    [Fact]
    public async Task A_scan_ocr_was_unsure_of_is_unsure_without_asking_the_model_and_a_clear_one_is_classified()
    {
        _model.Ocr = new OcrSummary(1, [], 0, 0.42, 0.42, true, "eng", 500);

        var (_, unsure) = await UploadAndRunAsync("Some blurry document.");

        Assert.Equal("Rejected", unsure.GetProperty("status").GetString());
        Assert.Equal("data.classify_unsure", unsure.GetProperty("failureCode").GetString());
        var result = Step(unsure, "classify")!.Value.GetProperty("result");
        Assert.Equal("ocr_low_confidence", Assert.Single(result.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(0.42, result.GetProperty("ocr").GetProperty("lowestConfidence").GetDouble());
        Assert.Empty(_model.ClassifyRequests);

        _model.Ocr = new OcrSummary(1, [], 0, 0.95, 0.95, false, "eng", 500);
        _model.ClassifyResult = FakeAiExtract.Answer("""{ "category": "invoice" }""");
        var (_, clear) = await UploadAndRunAsync("Invoice INV-1001");
        Assert.Equal("invoice", Step(clear, "classify")!.Value.GetProperty("outputPort").GetString());
        Assert.Equal(1, Step(clear, "classify")!.Value.GetProperty("result").GetProperty("ocr").GetProperty("pages").GetInt32());
    }

    [Fact]
    public async Task A_scanned_pdf_fails_the_step_without_calling_the_model()
    {
        _model.PdfText = null;
        var key = await Kit.PublishDefinitionAsync(Definition());
        var id = await UploadAsync(key, "scan.pdf", Encoding.ASCII.GetBytes($"%PDF-1.7\n% synthetic scan {Guid.NewGuid():N}\n%%EOF\n"));

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.classify_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("extract.no_text", Assert.Single(Step(done, "classify")!.Value.GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Empty(_model.ClassifyRequests);
    }

    [Fact]
    public async Task A_blocked_document_leaves_by_failed()
    {
        _model.Failure = AiExtractResult.Failure("ai.content_filtered", retryable: false);

        var (id, done) = await UploadAndRunAsync("Some document.");

        Assert.Equal(("Rejected", "data.classify_invalid"), (done.GetProperty("status").GetString(), done.GetProperty("failureCode").GetString()));
        var use = Assert.Single(_model.ClassifyRequests).Use!;
        Assert.Equal((AiUse.ClassifyDocument, id.ToString()), (use.Feature, use.EntityId));
        Assert.NotNull(use.WorkflowId);
    }

    [Fact]
    public async Task A_bad_answer_fails_the_run_at_once()
    {
        _model.Failure = AiExtractResult.Failure("ai.bad_answer", retryable: false);

        var (_, done) = await UploadAndRunAsync("Some document.");

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("ai.bad_answer", done.GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task Publishing_audits_the_model_and_the_category_names()
    {
        var key = await Kit.PublishDefinitionAsync(Definition());

        var details = await Kit.WithDbAsync(async db =>
        {
            var workflowId = await db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
            return await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.EntityId == workflowId.ToString()).Select(a => a.Details ?? "").SingleAsync();
        });

        using var doc = JsonDocument.Parse(details);
        var entry = Assert.Single(doc.RootElement.GetProperty("aiClassifications").EnumerateArray());
        Assert.Equal("classify", entry.GetProperty("nodeId").GetString());
        Assert.Equal("model-server", entry.GetProperty("connection").GetString());
        Assert.Equal("qwen2.5:1.5b", entry.GetProperty("model").GetString());
        Assert.Equal(["invoice", "statement", "other"], entry.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
    }
}
