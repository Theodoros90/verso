using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Call SOAP service step in real runs (ADR 0082). The answer's effect on the data is read from a Generate JSON step after it, which writes all of the
/// data. The service is a <see cref="FakeSoapCall"/>; its checks and the HTTP side are covered by <see cref="SoapCallTests"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class CallSoapExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeSoapCall _soap = new() { Body = "<Resp xmlns=\"urn:r\"><name>Eleni</name><acc>007</acc></Resp>" };
    private byte[]? _written;
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Node(string id, string type, JsonNode config) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
    };

    private static JsonObject Edge(string id, string source, string port, string target) =>
        new() { ["id"] = id, ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>trigger → soap (done, and fault when asked) → json (all of the data) → archive.</summary>
    private static JsonObject Flow(string effect, bool faultHandled = false, string values = "", string body = "<Get xmlns=\"urn:c\"><no>{{invoice.number}}</no><r>{{verso.requestId}}</r></Get>")
    {
        var soap = new JsonObject
        {
            ["connection"] = "core", ["path"] = "/Customers.svc", ["version"] = "1.1", ["action"] = "urn:Get", ["effect"] = effect, ["body"] = body,
            ["header"] = "<Tenant xmlns=\"urn:h\">{{customer.name}}</Tenant>", ["values"] = values, ["resultName"] = "soap",
        };
        var edges = new JsonArray(Edge("e1", "trigger", "out", "soap"), Edge("e2", "soap", "done", "json"), Edge("e3", "json", "success", "archive"));
        if (faultHandled)
        {
            edges.Add(Edge("e4", "soap", "fault", "json"));
        }

        return new JsonObject
        {
            ["nodes"] = new JsonArray(
                Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" }),
                Node("soap", "call-soap", soap),
                Node("json", "generate-json", new JsonObject { ["mode"] = "data", ["json"] = "", ["dataPath"] = "", ["fileName"] = "all", ["indent"] = false, ["schema"] = "" }),
                Node("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = edges,
        };
    }

    private Task EngineAsync(Guid id, CancellationToken ct = default) => Kit.RunEngineAsync(id, new FakePdfPrinter(), _store, _jobs, soap: _soap, ct: ct);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject flow, JsonNode? data = null)
    {
        var id = await Kit.SubmitNewAsync(await Kit.PublishDefinitionAsync(flow), data ?? ExecutionTestKit.Sample);
        await EngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement Step(JsonElement execution, string id = "soap") =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == id);

    /// <summary>The run's <c>soap</c> field as the JSON step after it saw it.</summary>
    private async Task<JsonElement> SoapDataAsync(Guid id)
    {
        var key = await Kit.WithDbAsync(db => db.Documents.Where(d => d.ExecutionId == id).Select(d => d.StorageKey).SingleAsync());
        _written = await _store.ReadAsync(key, CancellationToken.None);
        return JsonSerializer.Deserialize<JsonElement>(_written!).GetProperty("soap");
    }

    private Task<List<string?>> AuditAsync(Guid id) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "SoapCallExecuted").Select(a => a.Details).ToListAsync());

    private static (string?, string?) Ending(JsonElement done) =>
        (done.GetProperty("status").GetString(), done.TryGetProperty("failureCode", out var c) ? c.GetString() : null);

    [Fact]
    public async Task A_reading_call_merges_the_answer_and_stores_none_of_it_in_the_step()
    {
        var (id, done) = await RunAsync(Flow("reads"));

        Assert.Equal(("Succeeded", null), Ending(done));
        var request = Assert.Single(_soap.Requests);
        Assert.Equal(("core", "/Customers.svc", "1.1", "urn:Get", false), (request.ConnectionKey, request.Path, request.Version, request.Action, request.Changes));
        Assert.Equal(CallSoapStep.RequestIdFor(id, "soap", 0), request.RequestId);
        var sent = Encoding.UTF8.GetString(request.Envelope);
        Assert.Contains($"<Get xmlns=\"urn:c\"><no>INV-2026-003901</no><r>{request.RequestId}</r></Get></soap:Body>", sent, StringComparison.Ordinal);
        Assert.Contains("<Tenant xmlns=\"urn:h\">", sent, StringComparison.Ordinal);
        Assert.Equal("007", (await SoapDataAsync(id)).GetProperty("Resp").GetProperty("acc").GetString());
        Assert.DoesNotContain("Eleni", Step(done).GetProperty("result").GetRawText(), StringComparison.Ordinal);
        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    public async Task A_changing_call_keeps_the_chosen_values_and_is_audited_without_them()
    {
        var (id, done) = await RunAsync(Flow("changes", values: "who = Resp.name\naccounts = Resp.acc[]"));

        Assert.Equal(("Succeeded", null), Ending(done));
        Assert.Equal("""{"who":"Eleni","accounts":["007"]}""", (await SoapDataAsync(id)).GetRawText());
        Assert.True(Step(done).GetProperty("result").GetProperty("answerKept").GetBoolean());
        var audit = Assert.Single(await AuditAsync(id))!;
        Assert.Contains("\"action\":\"urn:Get\"", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("Eleni", audit, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("reads", 2)]
    [InlineData("changes", 1)]
    public async Task A_resumed_run_reads_again_but_never_repeats_a_change(string effect, int calls)
    {
        _store.FailWrites = true;
        var (id, stopped) = await RunAsync(Flow(effect));
        Assert.NotEqual("Succeeded", Ending(stopped).Item1);

        _store.FailWrites = false;
        await EngineAsync(id);

        Assert.Equal(("Succeeded", null), Ending(await Kit.GetExecutionAsync(id)));
        Assert.Equal(calls, _soap.Requests.Count);
        Assert.Equal("Eleni", (await SoapDataAsync(id)).GetProperty("Resp").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_resumed_read_that_now_fails_ends_with_restore()
    {
        _store.FailWrites = true;
        var (id, _) = await RunAsync(Flow("reads"));
        _store.FailWrites = false;
        _soap.Next.Enqueue(FakeSoapCall.Fault("Server"));
        await EngineAsync(id);
        Assert.Equal(("Failed", "soap.restore"), Ending(await Kit.GetExecutionAsync(id)));
    }

    [Theory]
    [InlineData("reads", "Client")]
    [InlineData("changes", "Server")]
    public async Task A_handled_fault_is_data_and_is_not_called_again_on_resume(string effect, string code)
    {
        _soap.Next.Enqueue(FakeSoapCall.Fault(code));
        _store.FailWrites = true;
        var (id, stopped) = await RunAsync(Flow(effect, faultHandled: true));
        Assert.Equal("fault", Step(stopped).GetProperty("outputPort").GetString());
        _store.FailWrites = false;
        await EngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal(("Succeeded", null), Ending(done));
        Assert.Single(_soap.Requests);
        var data = await SoapDataAsync(id);
        Assert.Equal((code, "secret reason", "E17"), (data.GetProperty("code").GetString(), data.GetProperty("reason").GetString(), data.GetProperty("detail").GetProperty("no").GetString()));
        Assert.Equal(code, Step(done).GetProperty("result").GetProperty("faultCode").GetString());
        Assert.Equal(effect == "changes" ? 1 : 0, (await AuditAsync(id)).Count);
        Assert.All(await AuditAsync(id), a => Assert.DoesNotContain("secret", a!, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("reads", "Client", "Rejected", "data.soap_fault")]
    [InlineData("reads", "Server", "Failed", "soap.fault")]
    [InlineData("changes", "Server", "Failed", "soap.fault")]
    [InlineData("changes", "VersionMismatch", "Failed", "soap.version_mismatch")]
    public async Task An_unhandled_fault_ends_the_run_without_a_retry(string effect, string code, string status, string failure)
    {
        _soap.Next.Enqueue(FakeSoapCall.Fault(code));
        var (id, done) = await RunAsync(Flow(effect));

        Assert.Equal((status, failure), Ending(done));
        Assert.Single(_soap.Requests);
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain("secret reason", done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
        Assert.Equal(effect == "changes" ? 1 : 0, (await AuditAsync(id)).Count);
    }

    [Fact]
    public async Task An_operator_retry_after_a_fault_on_the_services_side_calls_again()
    {
        _soap.Next.Enqueue(FakeSoapCall.Fault("Server"));
        var (id, _) = await RunAsync(Flow("changes"));
        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }

        await EngineAsync(id);
        Assert.Equal(("Succeeded", null), Ending(await Kit.GetExecutionAsync(id)));
        Assert.Equal(_soap.Requests[0].RequestId, _soap.Requests[1].RequestId);
    }

    [Fact]
    public async Task A_timeout_is_retried_for_a_read_and_an_unknown_outcome_for_a_change()
    {
        _soap.Next.Enqueue(SoapCallResult.Doubtful("api.timeout"));
        await RunAsync(Flow("reads"));
        Assert.Single(_jobs.Scheduled);

        _soap.Next.Enqueue(SoapCallResult.Doubtful("api.timeout"));
        var (id, done) = await RunAsync(Flow("changes"));
        Assert.Equal(("Failed", "soap.outcome_unknown"), Ending(done));
        Assert.Single(_jobs.Scheduled); // still only the read's
        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    public async Task A_change_found_running_is_not_called_again()
    {
        var id = await Kit.SubmitNewAsync(await Kit.PublishDefinitionAsync(Flow("changes")), ExecutionTestKit.Sample);
        using (var shutdown = new CancellationTokenSource())
        {
            _soap.During = shutdown.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EngineAsync(id, shutdown.Token));
            _soap.During = null;
        }

        await EngineAsync(id);
        Assert.Equal(("Failed", "soap.outcome_unknown"), Ending(await Kit.GetExecutionAsync(id)));
        Assert.Single(_soap.Requests);
    }

    [Fact]
    public async Task Data_that_cannot_make_the_request_is_rejected_and_nothing_is_sent()
    {
        var data = ExecutionTestKit.Sample.DeepClone();
        data["invoice"]!.AsObject().Remove("number");
        var (_, done) = await RunAsync(Flow("changes"), data);
        Assert.Equal(("Rejected", "data.soap_invalid"), Ending(done));
        Assert.Contains("xml.value_missing", Step(done).GetProperty("result").GetRawText(), StringComparison.Ordinal);
        Assert.Empty(_soap.Requests);
    }

    [Fact]
    public async Task A_request_that_uses_the_document_needs_one()
    {
        var (_, done) = await RunAsync(Flow("changes", body: "<Store>{{verso.document.content}}</Store>"));
        Assert.Equal(("Failed", "soap.no_document"), Ending(done));
        Assert.Empty(_soap.Requests);
    }

    [Fact]
    public async Task The_document_goes_into_the_request_in_base64()
    {
        var flow = Flow("changes", body: "<Store name=\"{{verso.document.fileName}}\">{{verso.document.content}}</Store>");
        flow["edges"] = new JsonArray(Edge("e1", "trigger", "out", "json"), Edge("e2", "json", "success", "soap"), Edge("e3", "soap", "done", "archive"));
        var (id, done) = await RunAsync(flow);
        Assert.Equal(("Succeeded", null), Ending(done));
        var key = await Kit.WithDbAsync(db => db.Documents.Where(d => d.ExecutionId == id).Select(d => d.StorageKey).SingleAsync());
        var file = await _store.ReadAsync(key, CancellationToken.None);
        Assert.Contains($"<Store name=\"all.json\">{Convert.ToBase64String(file!)}</Store>", Encoding.UTF8.GetString(Assert.Single(_soap.Requests).Envelope), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("reads", 1)]
    [InlineData("changes", 0)]
    public async Task A_test_run_really_reads_but_only_simulates_a_change(string effect, int calls)
    {
        var key = await Kit.PublishDefinitionAsync(Flow(effect));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["data"] = ExecutionTestKit.Sample.DeepClone() });
        Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
        var id = (await ExecutionTestKit.ReadAsync(start)).GetProperty("executionId").GetGuid();
        await EngineAsync(id);
        Assert.Equal("Succeeded", Ending(await Kit.GetExecutionAsync(id)).Item1);
        Assert.Equal(calls, _soap.Requests.Count);
    }

    [Fact]
    public async Task Publishing_audits_the_request_templates()
    {
        var key = await Kit.PublishDefinitionAsync(Flow("reads"));
        var details = await Kit.WithDbAsync(async db =>
        {
            var id = await db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
            return await db.AuditEntries.Where(a => a.Action == "WorkflowPublished" && a.Details!.Contains("soapCalls") && a.EntityId == id.ToString()).Select(a => a.Details).SingleAsync();
        });
        var call = JsonDocument.Parse(details!).RootElement.GetProperty("soapCalls")[0];
        Assert.Equal(("reads", "urn:Get"), (call.GetProperty("effect").GetString(), call.GetProperty("action").GetString()));
        Assert.Contains("{{invoice.number}}", call.GetProperty("body").GetString(), StringComparison.Ordinal);
    }
}
