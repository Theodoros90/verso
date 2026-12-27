using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Deliver via API step in a real run (ADR 0041, engine side): the run's PDF (or its data as JSON, or both) goes to the service once, at the path built
/// from the data, with an idempotency key derived from the run; a path value the data can't give, or an API that refuses the request as invalid, rejects the
/// run; every other failure fails the run and is never retried; a step found Running is an unknown outcome; a delivered step is never repeated on resume and
/// its kept answer comes back from its result; a step without a connection stays simulated. The API is a <see cref="FakeApiDelivery"/>; the service's checks
/// are covered by ApiDeliveryServiceTests and the HTTP side by HttpApiDeliverySenderTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DeliverApiExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeApiDelivery _api = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Deliver(string body = "document", string path = "/invoices/{{invoice.number}}/documents", string dataPath = "", string resultName = "") => new()
    {
        ["connection"] = "partner",
        ["path"] = path,
        ["body"] = body,
        ["dataPath"] = dataPath,
        ["resultName"] = resultName,
        ["maxResponseKB"] = 8,
        ["timeoutSeconds"] = 20,
    };

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id, CancellationToken ct = default) => Kit.RunEngineAsync(id, _printer, _store, _jobs, apiDelivery: _api, ct: ct);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, JsonNode? data = null)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(deliverConfig: config);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private Task<List<string>> EventTypesAsync(Guid id) =>
        Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == id).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync());

    private Task<List<string?>> DeliveryAuditAsync(Guid id) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "ApiDeliverySent").Select(a => a.Details).ToListAsync());

    private async Task AssertFailedWithoutRetryAsync(Guid id, JsonElement done, string code, int calls)
    {
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Equal("Failed", Step(done, "deliver").GetProperty("status").GetString());
        Assert.Equal(calls, _api.CallCount);
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));
        Assert.Equal("Pending", Step(done, "archive").GetProperty("status").GetString());
        Assert.Empty(await DeliveryAuditAsync(id));
    }

    [Fact]
    public async Task Posts_the_runs_pdf_once_with_its_type_name_and_an_idempotency_key()
    {
        var (id, done) = await RunAsync(Deliver());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal("partner", request.ConnectionKey);
        Assert.Equal("/invoices/INV-2026-003901/documents", request.Path);
        Assert.Equal("application/pdf", request.ContentType);
        Assert.Equal("INV-2026-003901.pdf", request.FileName);
        Assert.StartsWith("%PDF-1.7", Encoding.ASCII.GetString(request.Body), StringComparison.Ordinal);
        Assert.Equal(DeliverApiStep.IdempotencyKey(id, "deliver", 0), request.IdempotencyKey);
        Assert.Matches("^verso-[0-9a-f]{32}$", request.IdempotencyKey);
        Assert.Equal(8 * 1024, request.MaxResponseBytes);
        Assert.Equal(TimeSpan.FromSeconds(20), request.Timeout);

        var step = Step(done, "deliver");
        Assert.Equal("delivered", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(201, result.GetProperty("status").GetInt32());
        Assert.Equal(request.Body.Length, result.GetProperty("bytesSent").GetInt32());
        Assert.Equal(request.IdempotencyKey, result.GetProperty("idempotencyKey").GetString());
        Assert.False(result.GetProperty("answerKept").GetBoolean());
        Assert.DoesNotContain("INV-2026-003901/documents", result.GetRawText(), StringComparison.Ordinal); // never the path
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());

        var audit = Assert.Single(await DeliveryAuditAsync(id));
        using var details = JsonDocument.Parse(audit!);
        Assert.Equal(["executionId", "nodeId", "iteration", "connection", "method", "status", "bytesSent", "idempotencyKey"], details.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Data_as_json_sends_the_part_at_the_data_path()
    {
        var (_, done) = await RunAsync(Deliver(body: "data", dataPath: "customer"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal("application/json", request.ContentType);
        Assert.Null(request.FileName);
        using var sent = JsonDocument.Parse(request.Body);
        Assert.Equal(ExecutionTestKit.Sample["customer"]!["name"]!.GetValue<string>(), sent.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Document_and_data_sends_one_json_with_the_document_in_base64()
    {
        var (_, done) = await RunAsync(Deliver(body: "document-and-data"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal("application/json", request.ContentType);
        using var sent = JsonDocument.Parse(request.Body);
        var document = sent.RootElement.GetProperty("document");
        Assert.Equal("INV-2026-003901.pdf", document.GetProperty("fileName").GetString());
        Assert.Equal("application/pdf", document.GetProperty("contentType").GetString());
        var bytes = document.GetProperty("content").GetBytesFromBase64();
        Assert.Equal(bytes.Length, document.GetProperty("sizeBytes").GetInt32());
        Assert.Equal(Verso.Application.Documents.DocumentKeys.Sha256Hex(bytes), document.GetProperty("sha256").GetString());
        Assert.Equal("INV-2026-003901", sent.RootElement.GetProperty("data").GetProperty("invoice").GetProperty("number").GetString());
    }

    private static JsonObject With(JsonObject config, params (string Name, string Value)[] settings)
    {
        foreach (var (name, value) in settings)
        {
            config[name] = value;
        }

        return config;
    }

    [Fact]
    public async Task Json_of_my_own_carries_data_and_the_document_in_base64()
    {
        var (id, done) = await RunAsync(With(Deliver(body: "json"), ("method", "PUT"), ("json", """
            { "ref": "INV:{{invoice.number}}", "customer": {{customer}}, "run": "{{verso.executionId}}",
              "file": { "name": "{{verso.document.fileName}}", "bytes": {{verso.document.sizeBytes}}, "sha256": "{{verso.document.sha256}}", "content": "{{verso.document.content}}" } }
            """)));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal("PUT", request.Method);
        Assert.Equal("application/json", request.ContentType);
        Assert.Null(request.FileName);
        using var sent = JsonDocument.Parse(request.Body);
        Assert.Equal("INV:INV-2026-003901", sent.RootElement.GetProperty("ref").GetString());
        Assert.Equal(ExecutionTestKit.Sample["customer"]!["name"]!.GetValue<string>(), sent.RootElement.GetProperty("customer").GetProperty("name").GetString());
        Assert.Equal(id.ToString("D"), sent.RootElement.GetProperty("run").GetString());
        var file = sent.RootElement.GetProperty("file");
        var bytes = file.GetProperty("content").GetBytesFromBase64();
        Assert.StartsWith("%PDF-1.7", Encoding.ASCII.GetString(bytes), StringComparison.Ordinal);
        Assert.Equal(bytes.Length, file.GetProperty("bytes").GetInt32());
        Assert.Equal(Verso.Application.Documents.DocumentKeys.Sha256Hex(bytes), file.GetProperty("sha256").GetString());

        var result = Step(done, "deliver").GetProperty("result");
        Assert.Equal("PUT", result.GetProperty("method").GetString());
        Assert.DoesNotContain("INV:", result.GetRawText(), StringComparison.Ordinal); // never the body
        using var audit = JsonDocument.Parse(Assert.Single(await DeliveryAuditAsync(id))!);
        Assert.Equal("PUT", audit.RootElement.GetProperty("method").GetString());
    }

    [Fact]
    public async Task A_form_upload_can_be_read_back_by_a_multipart_reader()
    {
        var (_, done) = await RunAsync(With(Deliver(body: "form"), ("filePart", "upload"), ("formFields", "type = INVOICE\nref = {{invoice.number}} ({{verso.document.contentType}})")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal("POST", request.Method);
        var boundary = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(request.ContentType).Parameters.Single(p => p.Name == "boundary").Value!;
        var form = await new Microsoft.AspNetCore.Http.Features.FormFeature(new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            Request = { ContentType = request.ContentType, Body = new MemoryStream(request.Body), ContentLength = request.Body.Length },
        }.Request).ReadFormAsync(CancellationToken.None);
        Assert.Equal(request.IdempotencyKey, boundary);
        Assert.Equal("INVOICE", form["type"].ToString());
        Assert.Equal("INV-2026-003901 (application/pdf)", form["ref"].ToString());
        var file = Assert.Single(form.Files);
        Assert.Equal(("upload", "INV-2026-003901.pdf", "application/pdf"), (file.Name, file.FileName, file.ContentType));
        using var copy = new MemoryStream();
        await file.CopyToAsync(copy);
        Assert.StartsWith("%PDF-1.7", Encoding.ASCII.GetString(copy.ToArray()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DELETE", "document")] // a DELETE never has a body, whatever the setting says
    [InlineData("POST", "none")]
    public async Task A_delete_or_an_empty_body_sends_nothing_but_the_path(string method, string body)
    {
        var (_, done) = await RunAsync(With(Deliver(body: body), ("method", method)));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_api.Requests);
        Assert.Equal(method, request.Method);
        Assert.Empty(request.Body);
        Assert.Equal("", request.ContentType);
        Assert.Equal("none", Step(done, "deliver").GetProperty("result").GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("json", "{ \"a\": \"{{invoice.missing}}\" }", "json.value_missing")]
    [InlineData("form", "a = {{invoice.missing}}", "deliver.value_missing")]
    [InlineData("form", "a = {{customer}}", "deliver.value_invalid")]
    public async Task A_body_the_data_cant_fill_rejects_without_calling(string body, string text, string code)
    {
        var (_, done) = await RunAsync(With(Deliver(body: body), ("json", text), ("formFields", text)));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.deliver_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal(code, Assert.Single(Step(done, "deliver").GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(0, _api.CallCount);
    }

    [Fact]
    public async Task A_json_answer_is_merged_under_the_result_name_and_kept_for_a_resume()
    {
        _api.Answer = """{ "id": "P-77", "accepted": true }""";
        var key = await Kit.PublishInvoiceWorkflowAsync(deliverConfig: Deliver(resultName: "delivery"));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        _api.During = (_, _) => _store.FailWrites = true; // the Archive step after the delivery hits a storage outage (retryable)
        await RunEngineAsync(id);
        _api.During = null;
        _store.FailWrites = false;
        Assert.Single(_jobs.Scheduled);

        await RunEngineAsync(id); // resumes: the delivery is not repeated, its answer comes back from the step result

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, _api.CallCount);
        Assert.Single(await DeliveryAuditAsync(id));
        var result = Step(done, "deliver").GetProperty("result");
        Assert.True(result.GetProperty("answerKept").GetBoolean());
        Assert.Equal("P-77", result.GetProperty("answer").GetProperty("id").GetString());
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/invoices/{{invoice.missing}}", "", "invoice.missing")]
    [InlineData("/invoices", "invoice.missing", "invoice.missing")]
    public async Task Data_that_cant_make_the_request_rejects_without_calling(string path, string dataPath, string field)
    {
        var (id, done) = await RunAsync(Deliver(body: dataPath.Length > 0 ? "data" : "document", path: path, dataPath: dataPath));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.deliver_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done, "deliver").GetProperty("outputPort").GetString());
        var issue = Assert.Single(Step(done, "deliver").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal(field, issue.GetProperty("field").GetString());
        Assert.Equal(0, _api.CallCount);
        Assert.Empty(await DeliveryAuditAsync(id));
    }

    [Fact]
    public async Task A_request_the_api_refuses_as_invalid_rejects_as_data()
    {
        _api.Result = ApiDeliveryResult.NotDelivered("api.rejected", 422);

        var (id, done) = await RunAsync(Deliver());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.deliver_invalid", done.GetProperty("failureCode").GetString());
        var issue = Assert.Single(Step(done, "deliver").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("api.rejected", issue.GetProperty("code").GetString());
        Assert.Equal(422, issue.GetProperty("status").GetInt32());
        Assert.Equal(1, _api.CallCount);
        Assert.Empty(_jobs.Scheduled);
        Assert.Empty(await DeliveryAuditAsync(id));
    }

    [Theory]
    [InlineData("api.sending_not_allowed", null)]
    [InlineData("api.connection_unavailable", null)]
    [InlineData("api.unauthorized", 401)]
    [InlineData("api.rate_limited", 429)]
    [InlineData("api.unreachable", null)]
    public async Task A_known_not_delivered_failure_fails_the_run_without_retry(string code, int? status)
    {
        _api.Result = ApiDeliveryResult.NotDelivered(code, status);

        var (id, done) = await RunAsync(Deliver());

        await AssertFailedWithoutRetryAsync(id, done, code, calls: 1);
        Assert.Contains(ApiDeliveryMessages.For(code), done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_outcome_fails_without_retry()
    {
        _api.Result = ApiDeliveryResult.Unknown(503);

        var (id, done) = await RunAsync(Deliver());

        await AssertFailedWithoutRetryAsync(id, done, "api.outcome_unknown", calls: 1);
        Assert.Equal(ApiDeliveryMessages.OutcomeUnknown, Step(done, "deliver").GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_unexpected_exception_fails_unknown_without_retry_and_without_its_text()
    {
        _api.Throw = new InvalidOperationException("partner said /secret/path");

        var (id, done) = await RunAsync(Deliver());

        await AssertFailedWithoutRetryAsync(id, done, "api.outcome_unknown", calls: 1);
        Assert.DoesNotContain("/secret/path", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_delivery_found_running_is_not_sent_again()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(deliverConfig: Deliver());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        using (var shutdown = new CancellationTokenSource())
        {
            _api.During = (_, _) => shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunEngineAsync(id, shutdown.Token));
            _api.During = null;
        }

        Assert.Equal("Running", Step(await Kit.GetExecutionAsync(id), "deliver").GetProperty("status").GetString());

        await RunEngineAsync(id); // the redelivered job does not post again

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("api.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Equal(
            "Step 'Deliver via API' was started but never recorded as finished (the Worker stopped or crashed): the delivery may or may not have reached the API. Check with the receiving system before retrying.",
            failed.GetProperty("failureMessage").GetString());
        Assert.Equal(1, _api.CallCount);
        Assert.Empty(_jobs.Scheduled);

        // An operator retry is a person's decision: it posts once more, with the same idempotency key.
        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }

        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _api.CallCount);
        Assert.Equal(_api.Requests[0].IdempotencyKey, _api.Requests[1].IdempotencyKey);
    }

    [Fact]
    public async Task A_step_without_a_connection_stays_simulated()
    {
        var (id, done) = await RunAsync(new JsonObject { ["url"] = "https://api.partner.example/documents" });

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(0, _api.CallCount);
        var result = Step(done, "deliver").GetProperty("result");
        Assert.True(result.GetProperty("simulated").GetBoolean());
        Assert.False(result.GetProperty("sent").GetBoolean());
        Assert.Empty(await DeliveryAuditAsync(id));
    }

    [Fact]
    public void Run_time_limit_or_a_surprise_during_a_delivery_is_a_non_retryable_unknown_failure()
    {
        using var config = JsonDocument.Parse("""{ "connection": "partner", "path": "/documents" }""");
        using var simulated = JsonDocument.Parse("""{ "url": "https://api.partner.example/documents" }""");
        using var limit = new CancellationTokenSource();
        limit.Cancel();

        var (code, message, retryable) = ExecutionEngine.Describe(new OperationCanceledException(), "deliver-api", limit.Token, config.RootElement);
        Assert.Equal("execution.timeout", code);
        Assert.False(retryable);
        Assert.Equal($"The run exceeded its time limit of 5 minutes while the delivery was being sent. {ApiDeliveryMessages.OutcomeUnknown}", message);
        Assert.Equal(("api.outcome_unknown", ApiDeliveryMessages.OutcomeUnknown, false),
            ExecutionEngine.Describe(new InvalidOperationException("x"), "deliver-api", CancellationToken.None, config.RootElement));
        Assert.True(ExecutionEngine.Describe(new InvalidOperationException("x"), "deliver-api", CancellationToken.None, simulated.RootElement).Retryable);
    }
}
