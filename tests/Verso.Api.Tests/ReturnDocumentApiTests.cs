using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using Verso.Api.Common;
using Verso.Application.Sealing;

namespace Verso.Api.Tests;

/// <summary>Return document (ADR 0086): a submission answered with its document, and collecting it later. The engine is run by hand, so each test decides how a run ends.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class ReturnDocumentApiTests : IDisposable
{
    private readonly MigratedDatabaseFixture _fixture;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;
    private readonly TestDocumentStore _store = new();
    private readonly RecordingExecutionJobs _jobs = new();

    public ReturnDocumentApiTests(MigratedDatabaseFixture fixture)
    {
        _fixture = fixture;
        _host = Host();
        _client = _host.CreateClientAs("dev.admin");
    }

    private ExecutionTestKit Kit => new(_fixture.Factory, _client);

    private WebApplicationFactory<Program> Host(params (string Key, string Value)[] settings) => _fixture.Factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("Documents:RootPath", _store.Root);
        foreach (var (key, value) in settings)
        {
            b.UseSetting(key, value);
        }
    });

    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        _store.Dispose();
    }

    private static JsonObject Node(string id, string type, JsonNode config) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
    };

    private static JsonObject Edge(string source, string port, string target) =>
        new() { ["id"] = $"{source}-{target}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>The steps between Generate PDF and the end, in a chain; by default only Return document, so nothing is archived.</summary>
    private async Task<string> PublishAsync(params (string Id, string Type, JsonNode Config, string Port)[] steps)
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" }),
            Node("pdf", "generate-pdf", new JsonObject { ["templateId"] = templateId.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "{{invoice.number}}.pdf" }));
        var edges = new JsonArray(Edge("trigger", "out", "pdf"));
        var previous = ("pdf", "success");
        foreach (var (id, type, config, port) in steps.Length > 0 ? steps : [Return])
        {
            nodes.Add(Node(id, type, config));
            edges.Add(Edge(previous.Item1, previous.Item2, id));
            previous = (id, port);
        }

        return await Kit.PublishDefinitionAsync(new JsonObject { ["nodes"] = nodes, ["edges"] = edges });
    }

    private static (string, string, JsonNode, string) Return => ("return", "return-document", new JsonObject(), "success");

    private static (string, string, JsonNode, string) Archive =>
        ("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() }, "");

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient client, string workflow, string key, string? prefer, JsonNode? data = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/workflows/{workflow}/executions", UriKind.Relative))
        {
            Content = JsonContent.Create(new JsonObject { ["data"] = data ?? ExecutionTestKit.Sample }),
        };
        request.Headers.Add("Idempotency-Key", key);
        if (prefer is not null)
        {
            request.Headers.Add("Prefer", prefer);
        }

        return await client.SendAsync(request, ct);
    }

    /// <summary>The run of a submission that is still waiting for its answer.</summary>
    private async Task<Guid> RunOfAsync(string key)
    {
        for (var i = 0; i < 100; i++)
        {
            var id = await Kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.IdempotencyKey == key).Select(e => (Guid?)e.Id).SingleOrDefaultAsync());
            if (id is { } found)
            {
                return found;
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException("The submission never created a run.");
    }

    private Task RunEngineAsync(Guid id, FakePdfSeals? seals = null) => Kit.RunEngineAsync(id, new FakePdfPrinter(), _store, _jobs, seals: seals);

    private static string NewKey() => Guid.NewGuid().ToString("N");

    private static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static Task<HttpResponseMessage> CollectAsync(HttpClient client, Guid id) => client.GetAsync(new Uri($"/api/v1/executions/{id}/document", UriKind.Relative));

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Waiting_caller_gets_the_file_and_it_is_audited()
    {
        var workflow = await PublishAsync(Return, Archive);
        var key = NewKey();
        var waiting = SubmitAsync(_client, workflow, key, "respond-async, wait=20");
        var id = await RunOfAsync(key);
        Assert.False(waiting.IsCompleted);
        await RunEngineAsync(id);

        using var response = await waiting;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(("document", "wait=20", id.ToString(), "no-store", "nosniff"),
            (Header(response, "Verso-Result"), Header(response, "Preference-Applied"), Header(response, "Verso-Execution-Id"), Header(response, "Cache-Control"), Header(response, "X-Content-Type-Options")));

        var document = Assert.Single((await Kit.GetExecutionAsync(id)).GetProperty("documents").EnumerateArray());
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(document.GetProperty("sha256").GetString(), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        Assert.Equal("Archived", document.GetProperty("status").GetString()); // the answer waited for the whole run

        var audit = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().SingleAsync(a => a.EntityId == id.ToString() && a.Action == "DocumentReturned"));
        using var details = JsonDocument.Parse(audit.Details!);
        Assert.True(details.RootElement.GetProperty("direct").GetBoolean());
        Assert.Equal(document.GetProperty("id").GetGuid(), details.RootElement.GetProperty("documentId").GetGuid());
    }

    [Fact]
    public async Task Without_the_header_nothing_changes()
    {
        var workflow = await PublishAsync();
        var key = NewKey();
        using var first = await SubmitAsync(_client, workflow, key, null);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Null(Header(first, "Preference-Applied"));
        await RunEngineAsync(await RunOfAsync(key));

        using var replay = await SubmitAsync(_client, workflow, key, null);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("Succeeded", (await JsonAsync(replay)).GetProperty("status").GetString());

        // The same request with the header gets the finished run's document at once, without a second run.
        using var waited = await SubmitAsync(_client, workflow, key, "wait=20");
        Assert.Equal("document", Header(waited, "Verso-Result"));
    }

    [Fact]
    public async Task Time_running_out_gives_202_and_the_document_can_be_collected_later()
    {
        var workflow = await PublishAsync();
        var key = NewKey();
        using var late = await SubmitAsync(_client, workflow, key, "wait=1");
        Assert.Equal(HttpStatusCode.Accepted, late.StatusCode);
        Assert.Equal("wait=1", Header(late, "Preference-Applied"));
        var id = (await JsonAsync(late)).GetProperty("executionId").GetGuid();
        Assert.Equal($"/api/v1/executions/{id}", late.Headers.Location?.ToString());

        using (var early = await CollectAsync(_client, id))
        {
            await AssertProblemAsync(early, HttpStatusCode.Conflict, "return.not_ready");
        }

        await RunEngineAsync(id);
        using var collected = await CollectAsync(_client, id);
        Assert.Equal(HttpStatusCode.OK, collected.StatusCode);
        Assert.Equal("application/pdf", collected.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Generated", Assert.Single((await Kit.GetExecutionAsync(id)).GetProperty("documents").EnumerateArray()).GetProperty("status").GetString()); // never archived
    }

    [Fact]
    public async Task Only_the_submitter_gets_the_document()
    {
        var workflow = await PublishAsync();
        var key = NewKey();
        using var _ = await SubmitAsync(_client, workflow, key, null);
        var id = await RunOfAsync(key);
        await RunEngineAsync(id);
        using var other = _host.CreateClientAs("dev.operator");
        using var auditor = _host.CreateClientAs("dev.auditor");

        using var stranger = await CollectAsync(other, id);
        await AssertProblemAsync(stranger, HttpStatusCode.NotFound, "execution.not_found");
        using var reader = await CollectAsync(auditor, id);
        Assert.Equal(HttpStatusCode.Forbidden, reader.StatusCode);

        // Someone who sends the same key and data is told about the run as always, without its document.
        using var replay = await SubmitAsync(other, workflow, key, "wait=5");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Null(Header(replay, "Verso-Result"));
        Assert.Equal(id, (await JsonAsync(replay)).GetProperty("executionId").GetGuid());
        Assert.False(await Kit.WithDbAsync(db => db.AuditEntries.AnyAsync(a => a.EntityId == id.ToString() && a.Action == "DocumentReturned")));
    }

    [Fact]
    public async Task Failed_run_answers_500_with_its_code_and_gives_no_document()
    {
        var workflow = await PublishAsync(Return, ("seal", "seal-pdf", new JsonObject { ["seal"] = "bank" }, "success"), Archive);
        var key = NewKey();
        var waiting = SubmitAsync(_client, workflow, key, "wait=20");
        var id = await RunOfAsync(key);
        await RunEngineAsync(id, new FakePdfSeals { Failure = new PdfSealException("seal.certificate_missing", "Not there.") }); // fails after Return document has run

        using var response = await waiting;
        await AssertProblemAsync(response, HttpStatusCode.InternalServerError, "seal.certificate_missing");
        Assert.Equal(id, (await JsonAsync(response)).GetProperty("executionId").GetGuid());
        using var collected = await CollectAsync(_client, id);
        await AssertProblemAsync(collected, HttpStatusCode.Conflict, "return.run_failed");
    }

    [Fact]
    public async Task Rejected_run_answers_422_and_a_run_that_waits_for_a_person_202_at_once()
    {
        var invoice = await Kit.PublishInvoiceWorkflowAsync();
        var key = NewKey();
        var waiting = SubmitAsync(_client, invoice, key, "wait=20", ExecutionTestKit.Broken);
        await RunEngineAsync(await RunOfAsync(key));
        using (var rejected = await waiting)
        {
            await AssertProblemAsync(rejected, HttpStatusCode.UnprocessableEntity, "data.invalid");
        }

        var approval = await PublishAsync(("approve", "approval", new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" }, "approved"), Return);
        key = NewKey();
        var clock = Stopwatch.StartNew();
        waiting = SubmitAsync(_client, approval, key, "wait=30");
        await RunEngineAsync(await RunOfAsync(key));
        using var parked = await waiting;
        Assert.Equal(HttpStatusCode.Accepted, parked.StatusCode);
        Assert.Equal("AwaitingApproval", (await JsonAsync(parked)).GetProperty("status").GetString());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(28), $"waited {clock.Elapsed}");
    }

    [Fact]
    public async Task Run_without_the_step_answers_200_with_the_submission()
    {
        var workflow = await PublishAsync(Archive);
        var key = NewKey();
        var waiting = SubmitAsync(_client, workflow, key, "wait=20");
        var id = await RunOfAsync(key);
        await RunEngineAsync(id);

        using var response = await waiting;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Header(response, "Verso-Result"));
        Assert.Equal("Succeeded", (await JsonAsync(response)).GetProperty("status").GetString());
        using var collected = await CollectAsync(_client, id);
        await AssertProblemAsync(collected, HttpStatusCode.NotFound, "return.no_document");
    }

    [Fact]
    public async Task Expired_and_damaged_documents_are_refused()
    {
        var workflow = await PublishAsync();
        var key = NewKey();
        using var _ = await SubmitAsync(_client, workflow, key, null);
        var id = await RunOfAsync(key);
        await RunEngineAsync(id);

        foreach (var file in _store.Files(""))
        {
            await File.AppendAllTextAsync(file, "x");
        }

        using (var damaged = await CollectAsync(_client, id))
        {
            await AssertProblemAsync(damaged, HttpStatusCode.Conflict, "document.integrity_failed");
        }

        await Kit.WithDbAsync(db => db.Executions.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.CompletedAt, DateTimeOffset.UtcNow.AddHours(-25))));
        using var expired = await CollectAsync(_client, id);
        await AssertProblemAsync(expired, HttpStatusCode.Gone, "return.expired");
    }

    [Fact]
    public async Task Without_a_place_or_with_waiting_off_the_answer_is_the_ordinary_202()
    {
        var workflow = await PublishAsync();
        using var full = Host(("Limits:MaxWaitingRequests", "0"));
        using var off = Host(("Limits:MaxWaitSeconds", "0"));
        foreach (var host in new[] { full, off })
        {
            using var client = host.CreateClientAs("dev.admin");
            using var response = await SubmitAsync(client, workflow, NewKey(), "wait=20");
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Null(Header(response, "Preference-Applied"));
        }
    }

    [Fact]
    public async Task Caller_that_disconnects_doesnt_stop_the_run_and_gets_the_same_run_with_the_same_key()
    {
        var workflow = await PublishAsync();
        var key = NewKey();
        using var gone = new CancellationTokenSource();
        var waiting = SubmitAsync(_client, workflow, key, "wait=30", ct: gone.Token);
        var id = await RunOfAsync(key);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        var again = SubmitAsync(_client, workflow, key, "wait=30");
        await RunEngineAsync(id);
        using var response = await again;
        Assert.Equal("document", Header(response, "Verso-Result"));
        Assert.Equal(id.ToString(), Header(response, "Verso-Execution-Id"));
    }

    [Theory]
    [InlineData("wait=20", 20)]
    [InlineData("respond-async, wait=5", 5)]
    [InlineData("return=minimal; x=1, WAIT = \"7\"; y", 7)]
    [InlineData("wait=5, wait=9", 5)]
    [InlineData("wait=-3", 0)]
    [InlineData("wait=soon", 0)]
    [InlineData("wait", 0)]
    [InlineData("respond-async", 0)]
    [InlineData(null, 0)]
    public void Prefer_header_is_read_as_rfc_7240_says(string? header, int expected) =>
        Assert.Equal(expected, PreferHeader.WaitSeconds(new StringValues(header)));
}
