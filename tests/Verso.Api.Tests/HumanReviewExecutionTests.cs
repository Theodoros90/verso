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
using Verso.Application.Executions;
using Verso.Application.Uploads;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Human review step in a real run (ADR 0029): after Extract fields leaves by Needs review, the run waits; a person holding the reviewer role corrects a
/// value through <c>POST …/reviews/{nodeId}</c> and approves; the resumed run continues with the corrected value. Declined ends Rejected; the wrong role is
/// 403; a wrong type is 400; the run's document is served to the reviewer only, checked and audited; nothing to review fails the run. The model is a
/// <see cref="FakeAiExtract"/>; the Worker's document store is the test store, which the API host shares here.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class HumanReviewExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeAiExtract _model = new()
    {
        PdfText = "Synthetic Supplier Ltd\nInvoice number: INV-1001\nTotal due: see the statement",
        Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-1001", "total": null }"""),
    };

    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private sealed class Operator : ICurrentUser
    {
        public string Id => "synthetic.operator";
        public string Name => "Synthetic Operator";
        public IReadOnlyCollection<string> Roles => [Verso.Application.Roles.Operator];
    }

    private static JsonObject Position(int x, int y) => new() { ["x"] = x, ["y"] = y };

    /// <summary>File upload → extract (extracted → big; needs-review → review) → review (approved → big); big is an If / else on extracted.total > 1000.</summary>
    private static JsonObject Definition(string field = "extracted", string reviewer = "operator", string fields = "invoiceNumber: text required\ntotal: number required") => new()
    {
        ["nodes"] = new JsonArray(
            new JsonObject { ["id"] = "trigger", ["type"] = "file-upload", ["title"] = "File upload", ["position"] = Position(0, 80), ["config"] = new JsonObject { ["accept"] = "PDF", ["maxSize"] = "1mb", ["who"] = "staff" } },
            new JsonObject
            {
                ["id"] = "extract", ["type"] = "ai-extract", ["title"] = "Extract", ["position"] = Position(260, 80),
                ["config"] = new JsonObject
                {
                    ["connection"] = "model-server", ["model"] = "qwen2.5:1.5b", ["source"] = "upload", ["attachment"] = 1,
                    ["fields"] = fields, ["resultName"] = "extracted", ["timeoutSeconds"] = 30,
                },
            },
            new JsonObject
            {
                ["id"] = "review", ["type"] = "human-review", ["title"] = "Check the invoice", ["position"] = Position(260, 240),
                ["config"] = new JsonObject { ["field"] = field, ["reviewer"] = reviewer, ["escalateAfter"] = "24h", ["instructions"] = "Type the total from the PDF.", ["attachment"] = 1 },
            },
            new JsonObject
            {
                ["id"] = "big", ["type"] = "if-else", ["title"] = "Large invoice?", ["position"] = Position(520, 80),
                ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "extracted.total", "op": "greater-than", "compare": "value", "value": "1000" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
            }),
        ["edges"] = new JsonArray(
            JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "extract", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e2", "source": "extract", "sourcePort": "extracted", "target": "big", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e3", "source": "extract", "sourcePort": "needs-review", "target": "review", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e4", "source": "review", "sourcePort": "approved", "target": "big", "targetPort": "in" }""")),
    };

    private static byte[] SyntheticPdf() => Encoding.ASCII.GetBytes($"%PDF-1.7\n% synthetic invoice {Guid.NewGuid():N}\n%%EOF\n");

    private async Task<Guid> UploadAsync(string key, byte[] content)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        var user = new Operator();
        var service = new UploadService(db, new ExecutionService(db, _jobs, user, TimeProvider.System, NullLogger<ExecutionService>.Instance),
            user, TimeProvider.System, Options.Create(new UploadOptions()), NullLogger<UploadService>.Instance);
        var result = await service.AcceptAsync(key, "invoice.pdf", content, null, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value!.Execution.ExecutionId;
    }

    /// <summary>The engine with the API host's own document store, so the review document endpoint reads what the Worker staged.</summary>
    private Task RunEngineAsync(Guid id) =>
        Kit.RunEngineAsync(id, _printer, fixture.Factory.Services.GetRequiredService<Verso.Application.Documents.IDocumentStore>(), _jobs, aiExtract: _model);

    private async Task<(Guid Id, byte[] Pdf)> WaitingReviewAsync(string field = "extracted", string reviewer = "operator", string? fields = null)
    {
        var key = await Kit.PublishDefinitionAsync(fields is null ? Definition(field, reviewer) : Definition(field, reviewer, fields));
        var pdf = SyntheticPdf();
        var id = await UploadAsync(key, pdf);
        await RunEngineAsync(id);
        return (id, pdf);
    }

    private async Task<HttpResponseMessage> DecideAsync(Guid id, object body, string user = "dev.operator")
    {
        using var client = fixture.Factory.CreateClientAs(user);
        return await client.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/reviews/review", UriKind.Relative), body);
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task A_reviewer_corrects_a_value_and_the_run_continues_with_it()
    {
        var (id, _) = await WaitingReviewAsync();

        var waiting = await Kit.GetExecutionAsync(id);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());
        var request = Step(waiting, "review");
        Assert.Equal("Waiting", request.GetProperty("status").GetString());
        var result = request.GetProperty("result");
        Assert.Equal("extracted", result.GetProperty("field").GetString());
        Assert.Equal("Type the total from the PDF.", result.GetProperty("instructions").GetString());
        Assert.True(result.GetProperty("document").GetBoolean());
        Assert.Equal("INV-1001", result.GetProperty("values").GetProperty("invoiceNumber").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("values").GetProperty("total").ValueKind);

        using (var decided = await DecideAsync(id, new { decision = "approved", values = new { total = 1300.0 }, comment = "total from page 1" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("yes", Step(done, "big").GetProperty("outputPort").GetString()); // 1300 > 1000: the corrected value reached the next step
        var review = Step(done, "review").GetProperty("result");
        Assert.Equal("approved", review.GetProperty("decision").GetString());
        Assert.Equal(1300, review.GetProperty("values").GetProperty("total").GetDecimal());
        Assert.Equal(JsonValueKind.Null, review.GetProperty("original").GetProperty("total").ValueKind);
        Assert.Equal(["total"], review.GetProperty("changed").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(1, _model.CallCount); // the model is not asked again on resume

        var audit = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == ExecutionService.Actions.ReviewDecided).Select(a => a.Details!).SingleAsync());
        using var details = JsonDocument.Parse(audit);
        Assert.Equal(["total"], details.RootElement.GetProperty("changedFields").EnumerateArray().Select(c => c.GetString()));
        Assert.DoesNotContain("1300", audit, StringComparison.Ordinal); // names, never values
        Assert.DoesNotContain("INV-1001", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_list_with_a_cell_that_failed_its_check_is_reviewed_as_a_table_and_the_corrected_rows_continue()
    {
        // ADR 0067: the model returns the statement's rows; one amount isn't a number, so the run goes to review with the list shown as rows.
        _model.PdfText = "Invoice number: INV-1001\nTotal due 1300\nDescription      Amount\nAccount fee       12.50\nWire transfer     24.00";
        _model.Result = FakeAiExtract.Answer("""
            { "invoiceNumber": "INV-1001", "total": 1300,
              "lines": [ { "description": "Account fee", "amount": 12.5 }, { "description": "Wire transfer", "amount": "24,00" } ] }
            """);
        var (id, _) = await WaitingReviewAsync(fields: "invoiceNumber: text required\ntotal: number required\nlines: list(description: text required, amount: number required) required");

        var waiting = await Kit.GetExecutionAsync(id);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());
        var issues = Step(waiting, "extract").GetProperty("result").GetProperty("issues");
        Assert.Equal("lines[1].amount", Assert.Single(issues.EnumerateArray()).GetProperty("field").GetString());
        var shown = Step(waiting, "review").GetProperty("result").GetProperty("values").GetProperty("lines");
        Assert.Equal(2, shown.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, shown[1].GetProperty("amount").ValueKind);

        using (var decided = await DecideAsync(id, new { decision = "approved", values = new { lines = new object[] { new { }, new { amount = 24.0 } } } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var review = Step(done, "review").GetProperty("result");
        Assert.Equal(["lines[1].amount"], review.GetProperty("changed").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(24, review.GetProperty("values").GetProperty("lines")[1].GetProperty("amount").GetDecimal());
        Assert.Equal("Account fee", review.GetProperty("values").GetProperty("lines")[0].GetProperty("description").GetString());
    }

    [Fact]
    public async Task A_list_corrected_with_a_different_number_of_rows_is_refused_and_the_run_keeps_waiting()
    {
        _model.PdfText = "Total due 1300\nAccount fee 12.50";
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": null, "total": 1300, "lines": [ { "description": "Account fee", "amount": 12.5 } ] }""");
        var (id, _) = await WaitingReviewAsync(fields: "invoiceNumber: text required\ntotal: number required\nlines: list(description: text, amount: number)");

        using var refused = await DecideAsync(id, new { decision = "approved", values = new { lines = Array.Empty<object>() } });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("values.lines", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_declined_review_rejects_the_run_when_unconnected()
    {
        var (id, _) = await WaitingReviewAsync();

        using (var decided = await DecideAsync(id, new { decision = "declined", values = new { total = 5 } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("review.declined", done.GetProperty("failureCode").GetString());
        Assert.False(Step(done, "review").GetProperty("result").TryGetProperty("original", out _)); // a decline applies no corrections
    }

    [Fact]
    public async Task Only_the_reviewer_role_or_an_admin_may_decide()
    {
        var (id, _) = await WaitingReviewAsync(reviewer: "auditor");

        using (var forbidden = await DecideAsync(id, new { decision = "approved" }, user: "dev.operator"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        using var admin = await DecideAsync(id, new { decision = "approved" }, user: "dev.admin");
        Assert.Equal(HttpStatusCode.Accepted, admin.StatusCode);
    }

    [Fact]
    public async Task A_wrong_type_is_refused_and_the_run_keeps_waiting()
    {
        var (id, _) = await WaitingReviewAsync();

        // invoiceNumber was shown as text, so a number is refused; iban was not part of the review. (A value shown empty takes text or a number.)
        using var bad = await DecideAsync(id, new { decision = "approved", values = new { invoiceNumber = 7, iban = "x" } });

        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problem = await bad.Content.ReadAsStringAsync();
        Assert.Contains("values.invoiceNumber", problem, StringComparison.Ordinal);
        Assert.Contains("values.iban", problem, StringComparison.Ordinal);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        using var again = await DecideAsync(id, new { decision = "approved", values = new { total = 10 } });
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        using var twice = await DecideAsync(id, new { decision = "approved" });
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode); // already decided
    }

    [Fact]
    public async Task The_reviewer_can_open_the_runs_document_and_others_cannot()
    {
        var (id, pdf) = await WaitingReviewAsync();

        using (var reviewer = fixture.Factory.CreateClientAs("dev.operator"))
        using (var response = await reviewer.GetAsync(new Uri($"/api/v1/executions/{id}/reviews/review/document", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal(pdf, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        }

        using (var viewer = fixture.Factory.CreateClientAs("dev.viewer"))
        using (var refused = await viewer.GetAsync(new Uri($"/api/v1/executions/{id}/reviews/review/document", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using (var none = await _client.GetAsync(new Uri($"/api/v1/executions/{id}/reviews/nope/document", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        }

        var opened = await Kit.WithDbAsync(db => db.AuditEntries.CountAsync(a => a.EntityId == id.ToString() && a.Action == ExecutionService.Actions.ReviewDocumentOpened));
        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task Nothing_to_review_fails_the_run_with_a_clear_code()
    {
        var (id, _) = await WaitingReviewAsync(field: "missing");

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("review.not_reviewable", done.GetProperty("failureCode").GetString());
    }

    /// <summary>Extract fields that also reads handwriting (ADR 0090): every value is fine, and still a person must look, told which values only the model read.</summary>
    [Fact]
    public async Task A_document_read_from_pictures_always_waits_for_a_person_with_the_picture_values_named()
    {
        byte[] picture = [9, 8, 7, 6, 5, 4, 3, 2, 1];
        (_model.Pictures, _model.PicturesLeftOut, _model.OwnText) = ([picture, picture], 1, "Invoice number: INV-1001");
        _model.Ocr = new Verso.Application.Connections.OcrSummary(2, [], 0, 0.95, 0.95, false, "eng", 10);
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-1001", "total": 1300, "name": "By hand" }""");
        var definition = Definition(fields: "invoiceNumber: text required\ntotal: number required\nname: text");
        definition["nodes"]![1]!["config"]!["reading"] = "pictures";
        var key = await Kit.PublishDefinitionAsync(definition);
        var id = await UploadAsync(key, SyntheticPdf());

        await RunEngineAsync(id);

        Assert.Equal(2, Assert.Single(_model.Requests).Pictures.Count);
        var waiting = await Kit.GetExecutionAsync(id);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());
        var extract = Step(waiting, "extract");
        Assert.Equal("needs-review", extract.GetProperty("outputPort").GetString());
        var result = extract.GetProperty("result");
        Assert.Equal(["pictures_left_out", "picture_used"], result.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()));
        Assert.Equal((2, 1), (result.GetProperty("pictures").GetProperty("sent").GetInt32(), result.GetProperty("pictures").GetProperty("leftOut").GetInt32()));
        var review = Step(waiting, "review").GetProperty("result");
        Assert.Equal(["total", "name"], review.GetProperty("fromPicture").EnumerateArray().Select(n => n.GetString()));

        using (var decided = await DecideAsync(id, new { decision = "approved", values = new { name = "Corrected" } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        }

        await RunEngineAsync(id);
        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Single(_model.Requests); // a resumed run doesn't send the pictures again

        // No picture in history, events or audit; the publish audit says that pictures may be sent.
        var encoded = Convert.ToBase64String(picture);
        Assert.DoesNotContain(encoded, done.GetRawText(), StringComparison.Ordinal);
        var kept = await Kit.WithDbAsync(async db => string.Concat(
            string.Concat(await db.ExecutionEvents.Where(e => e.ExecutionId == id).Select(e => e.Data).ToListAsync()),
            string.Concat(await db.AuditEntries.Where(a => a.EntityId == id.ToString()).Select(a => a.Details).ToListAsync())));
        Assert.DoesNotContain(encoded, kept, StringComparison.Ordinal);
        var workflow = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        var published = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == workflow.ToString() && a.Details!.Contains("aiExtractions")).Select(a => a.Details!).SingleAsync());
        using var details = JsonDocument.Parse(published);
        Assert.Equal("pictures", details.RootElement.GetProperty("aiExtractions")[0].GetProperty("reading").GetString());
    }

    [Fact]
    public async Task A_digital_document_needs_no_review_even_when_the_step_reads_handwriting()
    {
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-1001", "total": 1300 }""");
        var definition = Definition();
        definition["nodes"]![1]!["config"]!["reading"] = "pictures";
        var id = await UploadAsync(await Kit.PublishDefinitionAsync(definition), SyntheticPdf());

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("extracted", Step(done, "extract").GetProperty("outputPort").GetString());
        Assert.Empty(Assert.Single(_model.Requests).Pictures);
    }
}
