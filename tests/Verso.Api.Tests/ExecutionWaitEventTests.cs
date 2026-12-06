using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Executions;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Wait for event step in a real run (ADR 0036), engine side: a real step parks the run with a wait row holding the key's fingerprint (never the
/// value), a redelivered job adds no second wait, an unusable key ends the run Rejected without waiting, and a step saved before stays simulated.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExecutionWaitEventTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    internal static JsonObject Wait(string correlation = "invoice.number", string? mode = "real", string eventName = "signature.completed") =>
        mode is null
            ? new JsonObject { ["event"] = eventName, ["correlation"] = correlation, ["timeout"] = "7d", ["preview"] = "received" }
            : new JsonObject { ["mode"] = mode, ["event"] = eventName, ["correlation"] = correlation, ["timeout"] = "7d", ["resultName"] = "signature" };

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

    [Fact]
    public async Task ARealWait_ParksTheRun_WithTheKeysFingerprintOnly()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(waitConfig: Wait());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        var before = DateTimeOffset.UtcNow;

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("AwaitingApproval", e.GetProperty("status").GetString());
        var step = Step(e, "wait");
        Assert.Equal("Waiting", step.GetProperty("status").GetString());
        Assert.Equal("signature.completed", step.GetProperty("result").GetProperty("event").GetString());
        Assert.DoesNotContain("INV-2026-003901", step.GetProperty("result").GetRawText());
        Assert.Equal(0, _printer.Calls); // nothing after the wait ran

        var wait = Assert.Single(await WithDb(db => db.EventWaits.Where(w => w.ExecutionId == id).ToListAsync()));
        Assert.Equal("wait", wait.NodeId);
        Assert.Equal("signature.completed", wait.EventName);
        Assert.Equal(DeduplicateStep.Hash("s:INV-2026-003901"), wait.KeyHash);
        Assert.Null(wait.ResolvedAt);
        Assert.InRange(wait.DueAt, before.AddDays(7).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(7).AddMinutes(1));
        Assert.Contains(await Kit.GetEventTypesAsync(id), t => t == "EventAwaited");
    }

    [Fact]
    public async Task ARedeliveredJob_AddsNoSecondWait()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(waitConfig: Wait());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        Assert.Equal(1, await WithDb(db => db.EventWaits.CountAsync(w => w.ExecutionId == id)));
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AMissingKey_EndsTheRunRejected_WithoutWaiting()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(waitConfig: Wait(correlation: "invoice.reference"));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", e.GetProperty("status").GetString());
        Assert.Equal("data.event_key_invalid", e.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(e, "wait").GetProperty("outputPort").GetString());
        Assert.Equal(0, await WithDb(db => db.EventWaits.CountAsync(w => w.ExecutionId == id)));
    }

    [Fact]
    public async Task AStepSavedBefore_StaysSimulated()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(waitConfig: Wait(mode: null));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", e.GetProperty("status").GetString());
        Assert.True(Step(e, "wait").GetProperty("result").GetProperty("simulated").GetBoolean());
        Assert.Equal(0, await WithDb(db => db.EventWaits.CountAsync(w => w.ExecutionId == id)));
    }
}
