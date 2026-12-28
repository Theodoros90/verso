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
using Verso.Application.Mail;
using Verso.Application.Mailboxes;
using Verso.Application.Uploads;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Extract fields step in a real run (engine side, ADR 0027): the file the trigger staged is read (upload or email attachment), the model's answer is checked
/// by Verso (text must be in the document, numbers and dates must parse), accepted values are merged under the result name, doubtful ones send the run to
/// 'needs-review' (Rejected when unconnected, an Approval when connected, resumed with the same values and no second model call), unreadable files fail the
/// run as Rejected without calling the model, call failures follow the retry rules, and the document's text never reaches history, events, audit or logs.
/// The model is a <see cref="FakeAiExtract"/>; the service and the HTTP sender are covered by AiExtractServiceTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExtractFieldsExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Connection = "model-server";
    private const string Fields = "invoiceNumber: text required\ninvoiceDate: date required\ntotal: number required\nreference: text";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeAiExtract _model = new() { Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-1001", "invoiceDate": "2026-11-30", "total": 1250.50, "reference": null }""") };
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static string Invoice(string extra = "") => $"Synthetic Supplier Ltd\nInvoice number: INV-1001\nInvoice date: 30 November 2026\nTotal due: EUR 1,250.50\n{extra}";

    private sealed class Operator : ICurrentUser
    {
        public string Id => "synthetic.operator";
        public string Name => "Synthetic Operator";
        public IReadOnlyCollection<string> Roles => [Verso.Application.Roles.Operator];
    }

    private static JsonObject Extract(string source = "upload", string fields = Fields) => new()
    {
        ["connection"] = Connection, ["model"] = "qwen2.5:7b-instruct", ["source"] = source, ["attachment"] = 1, ["fields"] = fields,
        ["resultName"] = "extracted", ["timeoutSeconds"] = 30,
    };

    private static JsonObject UploadTrigger() => new()
    {
        ["id"] = "trigger", ["type"] = "file-upload", ["title"] = "File upload", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject { ["accept"] = "PDF, TXT", ["maxSize"] = "1mb", ["who"] = "staff" },
    };

    /// <summary>trigger → extract (extracted) → done (an If / else whose outputs end the run as Succeeded); with review, extract (needs-review) → approve (approved) → done.</summary>
    private static JsonObject Definition(JsonObject trigger, JsonObject extract, bool review = false)
    {
        var nodes = new JsonArray(
            trigger,
            new JsonObject { ["id"] = "extract", ["type"] = "ai-extract", ["title"] = "Extract fields", ["position"] = new JsonObject { ["x"] = 260, ["y"] = 80 }, ["config"] = extract },
            new JsonObject
            {
                ["id"] = "done", ["type"] = "if-else", ["title"] = "Has a number", ["position"] = new JsonObject { ["x"] = 520, ["y"] = 80 },
                ["config"] = JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "extracted.invoiceNumber", "op": "is-not-empty", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }"""),
            });
        var edges = new JsonArray(
            JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "extract", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e2", "source": "extract", "sourcePort": "extracted", "target": "done", "targetPort": "in" }"""));
        if (review)
        {
            nodes.Add(new JsonObject
            {
                ["id"] = "approve", ["type"] = "approval", ["title"] = "Check the values", ["position"] = new JsonObject { ["x"] = 260, ["y"] = 240 },
                ["config"] = new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" },
            });
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "extract", "sourcePort": "needs-review", "target": "approve", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "approve", "sourcePort": "approved", "target": "done", "targetPort": "in" }"""));
        }

        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private async Task<T> WithDb<T>(Func<VersoDbContext, Task<T>> action)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<VersoDbContext>());
    }

    /// <summary>Uploads through the real service (as the upload endpoint does); returns the run.</summary>
    private async Task<Guid> UploadAsync(string key, string fileName, byte[] content)
    {
        var result = await WithDb(db =>
        {
            var user = new Operator();
            var service = new UploadService(db, new ExecutionService(db, _jobs, user, TimeProvider.System, NullLogger<ExecutionService>.Instance),
                user, TimeProvider.System, Options.Create(new UploadOptions()), NullLogger<UploadService>.Instance);
            return service.AcceptAsync(key, fileName, content, null, CancellationToken.None);
        });
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value!.Execution.ExecutionId;
    }

    private Task RunEngineAsync(Guid id, bool captureLogs = false) => Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model, captureLogs: captureLogs);

    private async Task<(Guid Id, JsonElement Done)> UploadAndRunAsync(string text, bool review = false, JsonObject? extract = null)
    {
        var key = await Kit.PublishDefinitionAsync(Definition(UploadTrigger(), extract ?? Extract(), review));
        var id = await UploadAsync(key, "invoice.txt", Encoding.UTF8.GetBytes(text));
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private async Task ApproveAsync(Guid id)
    {
        using var approver = fixture.Factory.CreateClientAs("dev.operator");
        using var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = "values checked" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Extracted_values_are_checked_merged_and_the_run_succeeds()
    {
        var (_, done) = await UploadAndRunAsync(Invoice());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_model.Requests);
        Assert.Equal(Connection, request.ConnectionKey);
        Assert.Equal("qwen2.5:7b-instruct", request.Model);
        Assert.Equal(["invoiceNumber", "invoiceDate", "total", "reference"], request.Fields.Select(f => f.Name));
        Assert.Contains("Invoice number: INV-1001", request.DocumentText, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), request.Timeout);

        var step = Step(done, "extract");
        Assert.Equal("extracted", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(Connection, result.GetProperty("connection").GetString());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Empty(result.GetProperty("issues").EnumerateArray());
        var fields = result.GetProperty("fields");
        Assert.Equal("INV-1001", fields.GetProperty("invoiceNumber").GetString());
        Assert.Equal("2026-11-30", fields.GetProperty("invoiceDate").GetString());
        Assert.Equal(1250.50m, fields.GetProperty("total").GetDecimal());
        Assert.Equal(JsonValueKind.Null, fields.GetProperty("reference").ValueKind); // optional and absent: null, no issue

        Assert.Equal("yes", Step(done, "done").GetProperty("outputPort").GetString()); // the next step saw extracted.invoiceNumber
        Assert.DoesNotContain("Synthetic Supplier Ltd", result.GetRawText(), StringComparison.Ordinal); // the document text is not kept
    }

    [Fact]
    public async Task A_value_not_in_the_document_goes_to_review_and_an_unconnected_review_rejects_the_run()
    {
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-9999", "invoiceDate": "2026-11-30", "total": 1250.50 }""");

        var (_, done) = await UploadAndRunAsync(Invoice());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.extract_needs_review", done.GetProperty("failureCode").GetString());
        var result = Step(done, "extract").GetProperty("result");
        Assert.Equal("needs-review", Step(done, "extract").GetProperty("outputPort").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("fields").GetProperty("invoiceNumber").ValueKind); // the invented value is never kept
        var issue = Assert.Single(result.GetProperty("issues").EnumerateArray());
        Assert.Equal("invoiceNumber", issue.GetProperty("field").GetString());
        Assert.Equal("not_in_document", issue.GetProperty("code").GetString());
        Assert.DoesNotContain("INV-9999", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_required_value_and_a_bad_date_go_to_review()
    {
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-1001", "invoiceDate": "30/11/2026", "total": null }""");

        var (_, done) = await UploadAndRunAsync(Invoice());

        var issues = Step(done, "extract").GetProperty("result").GetProperty("issues").EnumerateArray()
            .Select(i => (i.GetProperty("field").GetString(), i.GetProperty("code").GetString())).ToList();
        Assert.Equal([("invoiceDate", "not_a_date"), ("total", "missing")], issues);
    }

    [Fact]
    public async Task Review_by_approval_resumes_with_the_same_values_and_never_asks_the_model_twice()
    {
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-1001", "invoiceDate": "2026-11-30", "total": null }""");
        var (id, waiting) = await UploadAndRunAsync(Invoice(), review: true);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());

        // The model would now answer differently; the resumed run must not ask it.
        _model.Result = FakeAiExtract.Answer("""{ "invoiceNumber": "INV-2002", "invoiceDate": "2026-12-01", "total": 9 }""");
        await ApproveAsync(id);
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, _model.CallCount);
        Assert.Equal("yes", Step(done, "done").GetProperty("outputPort").GetString()); // the restored values reached the next step
        Assert.Equal("INV-1001", Step(done, "extract").GetProperty("result").GetProperty("fields").GetProperty("invoiceNumber").GetString());
    }

    [Fact]
    public async Task A_scanned_pdf_fails_the_step_and_rejects_the_run_without_calling_the_model()
    {
        _model.PdfText = null; // no text layer
        var key = await Kit.PublishDefinitionAsync(Definition(UploadTrigger(), Extract()));
        var id = await UploadAsync(key, "scan.pdf", Encoding.ASCII.GetBytes($"%PDF-1.7\n% synthetic scan {Guid.NewGuid():N}\n%%EOF\n"));

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.extract_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done, "extract").GetProperty("outputPort").GetString());
        Assert.Equal("extract.no_text", Assert.Single(Step(done, "extract").GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(0, _model.CallCount);
    }

    private static OcrSummary Scanned(double confidence, bool low = false) =>
        new(1, [new OcrSkippedPage(2, Verso.Rendering.PdfPageImage.Unsupported)], 0, confidence, confidence, low, "eng", 700);

    [Fact]
    public async Task A_document_read_through_ocr_goes_to_review_by_default_even_when_every_value_passes()
    {
        _model.Ocr = Scanned(0.93);

        var (_, done) = await UploadAndRunAsync(Invoice());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("needs-review", Step(done, "extract").GetProperty("outputPort").GetString());
        var result = Step(done, "extract").GetProperty("result");
        Assert.Equal("INV-1001", result.GetProperty("fields").GetProperty("invoiceNumber").GetString()); // the values are kept for the reviewer
        var codes = result.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
        Assert.Equal(["ocr_page_unsupported", "ocr_used"], codes);
        var ocr = result.GetProperty("ocr");
        Assert.Equal(1, ocr.GetProperty("pages").GetInt32());
        Assert.Equal(1, ocr.GetProperty("skipped").GetInt32());
        Assert.Equal(0.93, ocr.GetProperty("meanConfidence").GetDouble());
        Assert.Equal("eng", ocr.GetProperty("languages").GetString());
    }

    [Fact]
    public async Task An_uploaded_tiff_scan_is_read_through_ocr_and_goes_to_review()
    {
        _model.Ocr = Scanned(0.9) with { Pages = 2, Skipped = [] };
        var trigger = UploadTrigger();
        trigger["config"]!["accept"] = "PDF, TIFF";
        var key = await Kit.PublishDefinitionAsync(Definition(trigger, Extract()));
        byte[] tiff = [0x49, 0x49, 0x2A, 0x00, .. Encoding.ASCII.GetBytes("synthetic scan " + Guid.NewGuid())]; // the upload checks the header; the fake model reader reads it as its PdfText

        var id = await UploadAsync(key, "scan.tiff", tiff);
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("needs-review", Step(done, "extract").GetProperty("outputPort").GetString());
        Assert.Equal(2, Step(done, "extract").GetProperty("result").GetProperty("ocr").GetProperty("pages").GetInt32());
        Assert.Equal(1, _model.CallCount);
    }

    [Fact]
    public async Task With_review_only_when_unsure_a_confident_scan_is_extracted_and_an_unsure_one_reviewed()
    {
        var extract = Extract(fields: "invoiceNumber: text required");
        extract["ocrReview"] = ExtractFieldsStep.OcrReviewLowConfidence;
        _model.Ocr = Scanned(0.93) with { Skipped = [] };

        var (_, confident) = await UploadAndRunAsync(Invoice(), extract: (JsonObject)extract.DeepClone());
        Assert.Equal("extracted", Step(confident, "extract").GetProperty("outputPort").GetString());
        Assert.Equal("Succeeded", confident.GetProperty("status").GetString());

        _model.Ocr = Scanned(0.41, low: true) with { Skipped = [] };
        var (_, unsure) = await UploadAndRunAsync(Invoice(), extract: (JsonObject)extract.DeepClone());
        Assert.Equal("needs-review", Step(unsure, "extract").GetProperty("outputPort").GetString());
        Assert.Equal("ocr_low_confidence", Assert.Single(Step(unsure, "extract").GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Ocr_not_set_up_fails_the_run_once_without_calling_the_model()
    {
        _model.ReadProblem = "ocr.not_configured";

        var (_, failed) = await UploadAndRunAsync(Invoice());

        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("ocr.not_configured", failed.GetProperty("failureCode").GetString());
        Assert.Contains("Ocr:TessdataPath", failed.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, _model.CallCount);
    }

    /// <summary>
    /// ADR 0068 §7: a crash in Tesseract's native code kills the Worker mid-step and leaves the step Running. The next Worker reads it again (a crash counts as
    /// an attempt), and the third interruption ends the run Failed (step.attempts_exhausted) without reading or asking the model again, so a hostile image
    /// can't make the run loop.
    /// </summary>
    [Theory]
    [InlineData(1, "needs-review")]
    [InlineData(ExecutionEngine.MaxStepAttempts, null)]
    public async Task A_worker_killed_while_ocr_reads_is_read_again_and_the_third_interruption_fails_the_run(int interruptions, string? port)
    {
        _model.Ocr = Scanned(0.93) with { Skipped = [] };
        var key = await Kit.PublishDefinitionAsync(Definition(UploadTrigger(), Extract()));
        var id = await UploadAsync(key, "invoice.txt", Encoding.UTF8.GetBytes(Invoice()));

        // The Worker stops while the document is being read…
        using var shutdown = new CancellationTokenSource();
        _model.OnRead = () =>
        {
            shutdown.Cancel();
            throw new OperationCanceledException(shutdown.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: _model, ct: shutdown.Token));
        _model.OnRead = null;
        Assert.Equal("Succeeded", Step(await Kit.GetExecutionAsync(id), "trigger").GetProperty("status").GetString());

        // …and, as a killed process does, leaves the step Running after the given number of interrupted attempts.
        await WithDb(db => db.Database.ExecuteSqlAsync(
            $"UPDATE [executions].[ExecutionSteps] SET [Status] = 'Running', [Attempt] = {interruptions} WHERE [ExecutionId] = {id} AND [NodeId] = 'extract'"));
        await WithDb(db => db.Executions.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.LockedUntil, DateTimeOffset.UtcNow.AddSeconds(-1))));

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        if (port is null)
        {
            Assert.Equal("Failed", done.GetProperty("status").GetString());
            Assert.Equal("step.attempts_exhausted", done.GetProperty("failureCode").GetString());
            Assert.Equal(0, _model.CallCount);
        }
        else
        {
            Assert.Equal(port, Step(done, "extract").GetProperty("outputPort").GetString());
            Assert.Equal(interruptions + 1, Step(done, "extract").GetProperty("attempt").GetInt32());
            Assert.Equal(1, _model.CallCount);
        }
    }

    [Theory]
    [InlineData("ai.content_filtered")]
    [InlineData("ai.refused")]
    public async Task A_blocked_or_declined_document_leaves_by_failed_and_is_not_retried(string code)
    {
        _model.Failure = AiExtractResult.Failure(code, retryable: false) with { Provider = AiProviders.AzureOpenAi, PromptTokens = 10 };

        var (id, done) = await UploadAndRunAsync(Invoice());

        Assert.Equal(("Rejected", "data.extract_invalid"), (done.GetProperty("status").GetString(), done.GetProperty("failureCode").GetString()));
        var step = Step(done, "extract");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        Assert.Equal(code, Assert.Single(step.GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal("azure-openai", step.GetProperty("result").GetProperty("provider").GetString());
        var use = Assert.Single(_model.Requests).Use!;
        var workflowId = await WithDb(db => db.Executions.Where(e => e.Id == id).Select(e => e.WorkflowId).SingleAsync());
        Assert.Equal((AiUse.ExtractFields, id.ToString(), (Guid?)workflowId, "extract"), (use.Feature, use.EntityId, use.WorkflowId, use.NodeId));
    }

    [Fact]
    public async Task A_bad_answer_fails_the_run_at_once_and_a_timeout_is_retried()
    {
        _model.Failure = AiExtractResult.Failure("ai.bad_answer", retryable: false);
        var (_, failed) = await UploadAndRunAsync(Invoice());
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("ai.bad_answer", failed.GetProperty("failureCode").GetString());
        Assert.Equal(1, _model.CallCount);

        var retried = new FakeAiExtract { Result = _model.Result, Failure = AiExtractResult.Failure("api.timeout", retryable: true), FailTimes = 1 };
        var key = await Kit.PublishDefinitionAsync(Definition(UploadTrigger(), Extract()));
        var id = await UploadAsync(key, "invoice.txt", Encoding.UTF8.GetBytes(Invoice()));
        for (var attempt = 0; attempt < ExecutionEngine.MaxStepAttempts && (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString() is not ("Succeeded" or "Failed"); attempt++)
        {
            await Kit.RunEngineAsync(id, _printer, _store, _jobs, aiExtract: retried);
        }

        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, retried.CallCount);
    }

    [Fact]
    public async Task An_email_attachment_is_read_from_the_staged_copy()
    {
        var address = $"inbox-{Guid.NewGuid():N}"[..18] + "@bank.example";
        var connectionKey = $"mbx-{Guid.NewGuid():N}"[..20];
        using (var created = await _client.PostAsJsonAsync("/api/v1/mailbox-connections",
            new { key = connectionKey, name = "Inbox " + connectionKey, provider = "imap", address, server = "imap.bank.example", security = "tls", userName = "svc", secret = "not-a-real-password", allowReading = true }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var trigger = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "email-inbox", ["title"] = "Email inbox", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject
            {
                ["connection"] = connectionKey, ["folder"] = "Inbox", ["attachments"] = true, ["accept"] = "TXT", ["maxSize"] = "1mb",
                ["afterProcessing"] = "move", ["processedFolder"] = "Done",
            },
        };
        var key = await Kit.PublishDefinitionAsync(Definition(trigger, Extract(source: "attachment")));
        var box = new FakeMailbox(address);
        box.Add("1:1", "customer@bank.example", "Invoice", new MailContent("customer@bank.example", ["accounts@bank.example"], "Invoice",
            DateTimeOffset.Parse("2026-11-30T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "See attached.", [new MailFile("invoice.txt", Encoding.UTF8.GetBytes(Invoice()))]));
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var polling = new MailboxPolling(
                scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
                new MailboxReaders([new FakeMailboxReader(box)]), new MailboxConnectionOptions(), new MailboxPollingOptions(), _jobs, TimeProvider.System, NullLoggerFactory.Instance);
            await polling.RunOnceAsync(CancellationToken.None);
        }

        var id = await WithDb(db => db.Executions.Where(e => e.WorkflowKey == key).Select(e => e.Id).SingleAsync());
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Contains("INV-1001", Assert.Single(_model.Requests).DocumentText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_attachment_number_the_email_does_not_have_fails_the_step()
    {
        // A File upload workflow can't use 'attachment' (publish refuses it), so the case is an email with fewer attachments than the step asks for.
        var extract = Extract(source: "attachment");
        extract["attachment"] = 3;
        var address = $"inbox-{Guid.NewGuid():N}"[..18] + "@bank.example";
        var connectionKey = $"mbx-{Guid.NewGuid():N}"[..20];
        using (var created = await _client.PostAsJsonAsync("/api/v1/mailbox-connections",
            new { key = connectionKey, name = "Inbox " + connectionKey, provider = "imap", address, server = "imap.bank.example", security = "tls", userName = "svc", secret = "not-a-real-password", allowReading = true }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var trigger = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "email-inbox", ["title"] = "Email inbox", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["connection"] = connectionKey, ["folder"] = "Inbox", ["attachments"] = true, ["accept"] = "TXT", ["maxSize"] = "1mb", ["afterProcessing"] = "move", ["processedFolder"] = "Done" },
        };
        var key = await Kit.PublishDefinitionAsync(Definition(trigger, extract));
        var box = new FakeMailbox(address);
        box.Add("1:1", "customer@bank.example", "Invoice", new MailContent("customer@bank.example", ["accounts@bank.example"], "Invoice",
            DateTimeOffset.Parse("2026-11-30T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "See attached.", [new MailFile("invoice.txt", Encoding.UTF8.GetBytes(Invoice()))]));
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            await new MailboxPolling(
                scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
                new MailboxReaders([new FakeMailboxReader(box)]), new MailboxConnectionOptions(), new MailboxPollingOptions(), _jobs, TimeProvider.System, NullLoggerFactory.Instance)
                .RunOnceAsync(CancellationToken.None);
        }

        var id = await WithDb(db => db.Executions.Where(e => e.WorkflowKey == key).Select(e => e.Id).SingleAsync());
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("extract.no_source", Assert.Single(Step(done, "extract").GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(0, _model.CallCount);
    }

    [Fact]
    public async Task Publishing_audits_the_model_and_field_names_and_the_text_never_leaks()
    {
        // A PDF: a text upload's content is part of the run input on purpose (ADR 0023), a PDF's text exists only in the Worker while the step runs.
        var textMarker = "XTEXT" + Guid.NewGuid().ToString("N")[..12];
        _model.PdfText = Invoice(extra: "Internal note " + textMarker);
        var key = await Kit.PublishDefinitionAsync(Definition(UploadTrigger(), Extract()));
        var id = await UploadAsync(key, "invoice.pdf", Encoding.ASCII.GetBytes($"%PDF-1.7\n% synthetic invoice {Guid.NewGuid():N}\n%%EOF\n"));
        await RunEngineAsync(id, captureLogs: true);
        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Contains(textMarker, Assert.Single(_model.Requests).DocumentText, StringComparison.Ordinal); // the text was sent to the model

        var (published, rows) = await WithDb(async db =>
        {
            var workflowId = await db.Executions.Where(e => e.Id == id).Select(e => e.WorkflowId).SingleAsync();
            var audit = await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.EntityId == workflowId.ToString()).Select(a => a.Details ?? "").SingleAsync();
            var correlation = await db.Executions.Where(e => e.Id == id).Select(e => e.CorrelationId).SingleAsync();
            var eventData = await db.ExecutionEvents.Where(e => e.ExecutionId == id).Select(e => e.Type + " " + e.Data).ToListAsync();
            var stepRows = await db.ExecutionSteps.Where(s => s.ExecutionId == id).Select(s => s.Result + " " + s.Error).ToListAsync();
            var auditRows = await db.AuditEntries.Where(a => a.EntityId == id.ToString() || a.TraceId == correlation).Select(a => a.Action + " " + a.Details).ToListAsync();
            return (audit, string.Join('\n', eventData.Concat(stepRows).Concat(auditRows)));
        });

        using (var details = JsonDocument.Parse(published))
        {
            var extraction = Assert.Single(details.RootElement.GetProperty("aiExtractions").EnumerateArray());
            Assert.Equal("extract", extraction.GetProperty("nodeId").GetString());
            Assert.Equal(Connection, extraction.GetProperty("connection").GetString());
            Assert.Equal("qwen2.5:7b-instruct", extraction.GetProperty("model").GetString());
            Assert.Equal("upload", extraction.GetProperty("source").GetString());
            Assert.Equal(["invoiceNumber", "invoiceDate", "total", "reference"], extraction.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        }

        Assert.DoesNotContain(textMarker, done.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(textMarker, rows, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic Supplier Ltd", rows, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Factory.Logs.Entries, e => e.AllText.Contains(textMarker, StringComparison.Ordinal));
    }
}
