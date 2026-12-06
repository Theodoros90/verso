using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Executions;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// Events coming in for Wait for event steps (ADR 0036): <c>POST /api/v1/events</c> resolves the waits with the same event name and key, keeps the event's
/// data for the resumed run, and audits names and counts only; the Worker's timeout resolves waits past their due time; resolved waits are removed later.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class EventApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private async Task<T> WithDb<T>(Func<VersoDbContext, Task<T>> action)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<VersoDbContext>());
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    /// <summary>A unique event name per test, so tests sharing the database never resolve each other's waits.</summary>
    private static string NewEventName() => $"signature.completed-{Guid.NewGuid():N}";

    /// <summary>API trigger → wait (key document.id, data under 'signature') → If / else on signature.status (both outputs end the run Succeeded).</summary>
    private static JsonObject WaitThenCheck(string eventName, bool timeoutConnected = false)
    {
        var edges = new JsonArray(
            JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "wait", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e2", "source": "wait", "sourcePort": "received", "target": "check", "targetPort": "in" }"""));
        if (timeoutConnected)
        {
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "wait", "sourcePort": "timeout", "target": "check", "targetPort": "in" }"""));
        }

        return new JsonObject
        {
            ["nodes"] = new JsonArray(
                JsonNode.Parse("""{ "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/documents", "auth": "hmac-sha256" } }"""),
                new JsonObject
                {
                    ["id"] = "wait", ["type"] = "wait-event", ["title"] = "Wait for signature", ["position"] = new JsonObject { ["x"] = 260, ["y"] = 80 },
                    ["config"] = new JsonObject { ["mode"] = "real", ["event"] = eventName, ["correlation"] = "document.id", ["timeout"] = "24h", ["resultName"] = "signature" },
                },
                JsonNode.Parse("""
                    { "id": "check", "type": "if-else", "title": "Signed?", "position": { "x": 520, "y": 80 },
                      "config": { "conditions": [ { "join": "and", "field": "signature.status", "op": "equals", "compare": "value", "value": "completed" } ], "yesLabel": "Yes", "noLabel": "No" } }
                    """)),
            ["edges"] = edges,
        };
    }

    private async Task<Guid> StartWaitingRunAsync(string eventName, string documentId = "DOC-1", bool timeoutConnected = false)
    {
        var key = await Kit.PublishDefinitionAsync(WaitThenCheck(eventName, timeoutConnected));
        var id = await Kit.SubmitNewAsync(key, JsonNode.Parse($$"""{ "document": { "id": "{{documentId}}" } }""")!);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        return id;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostEventAsync(object body, HttpClient? client = null)
    {
        using var response = await (client ?? _client).PostAsJsonAsync(new Uri("/api/v1/events", UriKind.Relative), body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task AnEventWithTheSameKey_ResumesTheRun_WithItsData()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName);

        var (status, body) = await PostEventAsync(new { @event = eventName, key = "DOC-1", data = new { status = "completed", signedBy = 2 } });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, body.GetProperty("matched").GetInt32());
        Assert.Equal("Queued", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var wait = Step(done, "wait");
        Assert.Equal("received", wait.GetProperty("outputPort").GetString());
        Assert.Equal("completed", wait.GetProperty("result").GetProperty("data").GetProperty("status").GetString());
        Assert.Equal("yes", Step(done, "check").GetProperty("outputPort").GetString()); // the data was under 'signature' when the check ran
        Assert.NotNull((await WithDb(db => db.EventWaits.SingleAsync(w => w.ExecutionId == id))).ResolvedAt);
        Assert.Contains("EventResolved", await Kit.GetEventTypesAsync(id));
    }

    [Fact]
    public async Task AnEventWithAnotherKeyOrName_MatchesNothing()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName);

        Assert.Equal(0, (await PostEventAsync(new { @event = eventName, key = "DOC-2" })).Body.GetProperty("matched").GetInt32());
        Assert.Equal(0, (await PostEventAsync(new { @event = eventName + "x", key = "DOC-1" })).Body.GetProperty("matched").GetInt32());

        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheSameEventTwice_ResolvesTheWaitOnce()
    {
        var eventName = NewEventName();
        await StartWaitingRunAsync(eventName);

        Assert.Equal(1, (await PostEventAsync(new { @event = eventName, key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
        Assert.Equal(0, (await PostEventAsync(new { @event = eventName, key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
    }

    [Fact]
    public async Task OneEvent_ResolvesEveryRunWaitingForIt()
    {
        var eventName = NewEventName();
        var first = await StartWaitingRunAsync(eventName);
        var second = await StartWaitingRunAsync(eventName);

        Assert.Equal(2, (await PostEventAsync(new { @event = eventName, key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
        Assert.Equal("Queued", (await Kit.GetExecutionAsync(first)).GetProperty("status").GetString());
        Assert.Equal("Queued", (await Kit.GetExecutionAsync(second)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheAudit_RecordsTheEventNameAndCount_NeverTheKeyOrData()
    {
        var eventName = NewEventName();
        await StartWaitingRunAsync(eventName, documentId: "DOC-SECRET-7");

        await PostEventAsync(new { @event = eventName, key = "DOC-SECRET-7", data = new { status = "completed-confidential" } });

        var entry = await WithDb(db => db.AuditEntries.Where(a => a.Action == "EventReceived" && a.EntityId == eventName).SingleAsync());
        Assert.Contains("\"matched\":1", entry.Details);
        Assert.DoesNotContain("DOC-SECRET-7", entry.Details);
        Assert.DoesNotContain("confidential", entry.Details);
    }

    [Theory]
    [InlineData("""{ "key": "DOC-1" }""")]                                        // event is required
    [InlineData("""{ "event": "signature completed", "key": "DOC-1" }""")]        // a name, no spaces
    [InlineData("""{ "event": "signature.completed" }""")]                         // key is required
    [InlineData("""{ "event": "signature.completed", "key": { "id": 1 } }""")]   // a single value
    [InlineData("""{ "event": "signature.completed", "key": null }""")]
    [InlineData("""{ "event": "signature.completed", "key": "DOC-1", "data": [1] }""")] // data is an object
    public async Task AnInvalidEvent_Is400(string body)
    {
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(new Uri("/api/v1/events", UriKind.Relative), content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AKeyLongerThan200Characters_Is400()
    {
        var (status, _) = await PostEventAsync(new { @event = "signature.completed", key = new string('k', 201) });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task ARunWhoseKeyIsLongerThanAnEventMayCarry_IsRejected_WithoutWaiting()
    {
        var key = await Kit.PublishDefinitionAsync(WaitThenCheck(NewEventName()));
        var id = await Kit.SubmitNewAsync(key, JsonNode.Parse($$"""{ "document": { "id": "{{new string('k', WaitEventStep.MaxKeyLength + 1)}}" } }""")!);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.event_key_invalid", done.GetProperty("failureCode").GetString());
        var wait = Step(done, "wait");
        Assert.Equal("failed", wait.GetProperty("outputPort").GetString());
        Assert.Equal("event.key_too_long", wait.GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.False(await WithDb(db => db.EventWaits.AnyAsync(w => w.ExecutionId == id)));
    }

    [Fact]
    public async Task EventNames_MatchCaseSensitively()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName);

        Assert.Equal(0, (await PostEventAsync(new { @event = eventName.ToUpperInvariant(), key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(1, (await PostEventAsync(new { @event = eventName, key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
    }

    [Fact]
    public async Task AFailureOnOneWait_KeepsTheRunsAlreadyResumed_QueuedAndAudited_AndARetryResolvesTheRest()
    {
        var eventName = NewEventName();
        var first = await StartWaitingRunAsync(eventName);
        var second = await StartWaitingRunAsync(eventName);
        var connectionString = await WithDb(db => Task.FromResult(db.Database.GetConnectionString()!));
        var failing = new FailingSaveInterceptor(failOnCall: 2); // save 1 resolves the first wait, save 2 (the second wait) fails, save 3 is the audit
        await using (var db = new VersoDbContext(new DbContextOptionsBuilder<VersoDbContext>().UseSqlServer(connectionString).AddInterceptors(failing).Options))
        {
            var service = new EventService(db, _jobs, new SystemUser(), TimeProvider.System, NullLogger<EventService>.Instance);
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                service.ReceiveAsync(new ReceiveEventRequest(eventName, JsonSerializer.SerializeToElement("DOC-1"), null), CancellationToken.None));
        }

        Assert.Equal("Queued", (await Kit.GetExecutionAsync(first)).GetProperty("status").GetString());
        Assert.Contains(first, _jobs.Enqueued);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(second)).GetProperty("status").GetString());
        Assert.Null((await WithDb(db => db.EventWaits.SingleAsync(w => w.ExecutionId == second))).ResolvedAt);
        var entry = await WithDb(db => db.AuditEntries.Where(a => a.Action == "EventReceived" && a.EntityId == eventName).SingleAsync());
        Assert.Contains("\"matched\":1", entry.Details);
        Assert.Contains("\"failed\":1", entry.Details);

        // The sender's retry resolves the wait left open, and only that one.
        Assert.Equal(1, (await PostEventAsync(new { @event = eventName, key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
        Assert.Equal("Queued", (await Kit.GetExecutionAsync(second)).GetProperty("status").GetString());
    }

    /// <summary>Fails the n-th SaveChanges of its context with a database error that is not a concurrency conflict.</summary>
    private sealed class FailingSaveInterceptor(int failOnCall) : SaveChangesInterceptor
    {
        private int _calls;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ++_calls == failOnCall ? throw new DbUpdateException("Simulated database failure.") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [Fact]
    public async Task AViewer_CannotSendEvents()
    {
        using var viewer = fixture.Factory.CreateClient();
        viewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Verso.Api.Auth.DevUsers.Token("dev.viewer"));

        var (status, _) = await PostEventAsync(new { @event = "signature.completed", key = "DOC-1" }, viewer);

        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    // --- Timeout (the Worker's EventTimeoutService calls EventService.TimeOutDueAsync) ---

    private async Task MakeDueAsync(Guid executionId) =>
        await WithDb(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [ingestion].[EventWaits] SET [DueAt] = DATEADD(minute, -1, SYSDATETIMEOFFSET()) WHERE [ExecutionId] = {executionId}"));

    private async Task<int> TimeOutDueAsync() => await WithDb(db =>
        new EventService(db, _jobs, new SystemUser(), TimeProvider.System, NullLogger<EventService>.Instance).TimeOutDueAsync(CancellationToken.None));

    private sealed class SystemUser : Verso.Application.ICurrentUser
    {
        public string Id => "verso.worker";
        public string Name => "Verso Worker";
        public IReadOnlyCollection<string> Roles => [];
    }

    [Fact]
    public async Task AWaitPastItsDueTime_TimesOut_AndEndsTheRunRejectedWhenUnconnected()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName);
        await MakeDueAsync(id);

        Assert.True(await TimeOutDueAsync() >= 1);
        Assert.Equal("Queued", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("event.timed_out", done.GetProperty("failureCode").GetString());
        Assert.Equal("timeout", Step(done, "wait").GetProperty("outputPort").GetString());

        // A late event finds nothing to resolve.
        Assert.Equal(0, (await PostEventAsync(new { @event = eventName, key = "DOC-1" })).Body.GetProperty("matched").GetInt32());
    }

    [Fact]
    public async Task ATimeoutWithAConnectedPath_ContinuesDownIt()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName, timeoutConnected: true);
        await MakeDueAsync(id);

        await TimeOutDueAsync();
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("no", Step(done, "check").GetProperty("outputPort").GetString()); // no event data
    }

    [Fact]
    public async Task AWaitNotYetDue_IsLeftWaiting()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName);

        await TimeOutDueAsync();

        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ResolvedWaits_AreRemovedAfterSevenDays()
    {
        var eventName = NewEventName();
        var id = await StartWaitingRunAsync(eventName);
        await PostEventAsync(new { @event = eventName, key = "DOC-1" });
        await WithDb(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [ingestion].[EventWaits] SET [ResolvedAt] = DATEADD(day, -8, SYSDATETIMEOFFSET()) WHERE [ExecutionId] = {id}"));

        var removed = await WithDb(db => new EventService(db, _jobs, new SystemUser(), TimeProvider.System, NullLogger<EventService>.Instance).CleanUpAsync(CancellationToken.None));

        Assert.True(removed >= 1);
        Assert.False(await WithDb(db => db.EventWaits.AnyAsync(w => w.ExecutionId == id)));
    }
}
