using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Verso.Api.Tests;

/// <summary>
/// The designer's test run (ADR 0047): the definition runs in the engine as a test, every step that sends, writes, archives or waits for a person is
/// simulated and takes its main output, the document is still rendered, and test runs stay out of the run history unless asked for.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class TestRunTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly FakeEmailSender _email = new();
    private readonly FakePrintSpooler _spooler = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    private static readonly JsonObject SendConfig = new()
    {
        ["to"] = "{{customer.email}}", ["subject"] = "Invoice {{invoice.number}}", ["body"] = "Dear {{customer.name}}.", ["attach"] = "document",
    };

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private Task<Guid> WorkflowIdAsync(string key) => Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

    private Task<HttpResponseMessage> StartAsync(Guid workflowId, JsonNode? data, JsonNode? definition = null) =>
        _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{workflowId}/test-runs", UriKind.Relative),
            new JsonObject { ["definition"] = definition?.DeepClone(), ["data"] = data?.DeepClone() });

    private async Task<Guid> StartNewAsync(Guid workflowId, JsonNode data, JsonNode? definition = null)
    {
        using var response = await StartAsync(workflowId, data, definition);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var body = await ExecutionTestKit.ReadAsync(response);
        Assert.Equal(0, body.GetProperty("workflowVersion").GetInt32());
        return body.GetProperty("executionId").GetGuid();
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private async Task<JsonNode> PublishedDefinitionAsync(Guid workflowId) =>
        JsonNode.Parse((await Kit.WithDbAsync(db => db.WorkflowVersions.Where(v => v.WorkflowId == workflowId).Select(v => v.Definition).SingleAsync())))!;

    [Fact]
    public async Task ATestRun_RendersTheDocument_ButSendsNothing_AsksNoOne_AndArchivesNothing()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(sendConfig: SendConfig, approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var id = await StartNewAsync(await WorkflowIdAsync(key), ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, email: _email);
        var done = await Kit.GetExecutionAsync(id);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.True(done.GetProperty("isTest").GetBoolean());
        Assert.Equal(0, done.GetProperty("workflow").GetProperty("version").GetInt32());
        Assert.Empty(_email.Sent);
        Assert.Equal(1, _printer.Calls); // the PDF is rendered for real
        Assert.Empty(_store.Files("archive"));

        var approval = Step(done, "approve");
        Assert.Equal("approved", approval.GetProperty("outputPort").GetString());
        Assert.True(approval.GetProperty("result").GetProperty("simulated").GetBoolean());
        var send = Step(done, "send");
        Assert.Equal("sent", send.GetProperty("outputPort").GetString());
        Assert.True(send.GetProperty("result").GetProperty("test").GetBoolean());
        Assert.DoesNotContain("kestrel", send.GetProperty("result").GetRawText(), StringComparison.OrdinalIgnoreCase);
        var archive = Step(done, "archive");
        Assert.Equal("Succeeded", archive.GetProperty("status").GetString());
        Assert.True(archive.GetProperty("result").GetProperty("simulated").GetBoolean());

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, document.GetProperty("archive").ValueKind);
        Assert.Equal(0, await Kit.WithDbAsync(db => db.ArchiveRecords.CountAsync(a => a.DocumentId == document.GetProperty("id").GetGuid())));
    }

    [Fact]
    public async Task ATestRun_RunsTheSuppliedDefinition_NotThePublishedOne_AndKeepsItsCopy()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync();
        var workflowId = await WorkflowIdAsync(key);
        var definition = await PublishedDefinitionAsync(workflowId);
        // Unsaved edit: a Print queue step between the PDF and Archive.
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""{ "id": "print", "type": "print-queue", "title": "Print queue", "position": { "x": 780, "y": 200 }, "config": { "queue": "cyprus-print-nightly", "envelope": "c4", "duplex": false } }"""));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "print";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "print", "sourcePort": "queued", "target": "archive", "targetPort": "in" }"""));

        var id = await StartNewAsync(workflowId, ExecutionTestKit.Sample, definition);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, spooler: _spooler);
        var done = await Kit.GetExecutionAsync(id);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Empty(_spooler.Jobs);
        Assert.Equal("queued", Step(done, "print").GetProperty("outputPort").GetString());
        var stored = await Kit.WithDbAsync(db => db.Executions.Where(e => e.Id == id).Select(e => e.TestDefinition).SingleAsync());
        Assert.Contains("print-queue", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATestRun_ValidatesTheDataForReal_AndEndsRejected()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(rules: ExecutionTestKit.StandardRules);
        var id = await StartNewAsync(await WorkflowIdAsync(key), ExecutionTestKit.Broken);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        var done = await Kit.GetExecutionAsync(id);

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal(0, _printer.Calls);
    }

    [Fact]
    public async Task ADefinitionWithErrors_IsRefused_WithItsIssues_AndNothingIsQueued()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync();
        var workflowId = await WorkflowIdAsync(key);
        var definition = await PublishedDefinitionAsync(workflowId);
        definition["edges"]!.AsArray().Clear(); // nothing connected: an error for publishing, so for testing too
        var before = await Kit.WithDbAsync(db => db.Executions.CountAsync(e => e.WorkflowId == workflowId));

        using var response = await StartAsync(workflowId, ExecutionTestKit.Sample, definition);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ExecutionTestKit.ReadAsync(response);
        Assert.Equal("workflow.invalid", problem.GetProperty("code").GetString());
        Assert.NotEmpty(problem.GetProperty("issues").EnumerateArray());
        Assert.Equal(before, await Kit.WithDbAsync(db => db.Executions.CountAsync(e => e.WorkflowId == workflowId)));
    }

    [Fact]
    public async Task DataThatIsNotAnObject_IsRefused()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync();

        using var response = await StartAsync(await WorkflowIdAsync(key), JsonValue.Create("not an object"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TestRuns_StayOutOfTheRunHistory_UnlessAskedFor()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync();
        var real = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        var test = await StartNewAsync(await WorkflowIdAsync(key), ExecutionTestKit.Sample);

        var plain = await ExecutionTestKit.ReadAsync(await _client.GetAsync(new Uri($"/api/v1/executions?workflow={key}", UriKind.Relative)));
        var all = await ExecutionTestKit.ReadAsync(await _client.GetAsync(new Uri($"/api/v1/executions?workflow={key}&includeTests=true", UriKind.Relative)));

        Assert.Equal([real], plain.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        var items = all.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.True(items.Single(i => i.GetProperty("id").GetGuid() == test).GetProperty("isTest").GetBoolean());
        Assert.False(items.Single(i => i.GetProperty("id").GetGuid() == real).GetProperty("isTest").GetBoolean());
    }

    [Fact]
    public async Task AnUnknownWorkflow_IsNotFound()
    {
        using var response = await StartAsync(Guid.NewGuid(), ExecutionTestKit.Sample);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
