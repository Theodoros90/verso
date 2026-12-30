using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Ingestion;
using Verso.Domain.Executions;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Scheduled trigger (ADR 0026): the Worker's pass with a shifted clock, the one run it starts per scheduled time, the starting data, missed times,
/// a trigger that is switched off, and the publish audit. Synthetic values only. Each test publishes its own workflow, so its runs are found by key.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ScheduledTriggerTests : IDisposable
{
    private readonly MigratedDatabaseFixture _fixture;
    private readonly HttpClient _client;
    private readonly ExecutionTestKit _kit;
    private readonly RecordingExecutionJobs _jobs = new();

    public ScheduledTriggerTests(MigratedDatabaseFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Factory.CreateClient();
        _kit = new ExecutionTestKit(fixture.Factory, _client);
    }

    public void Dispose() => _client.Dispose();

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    private static JsonObject Trigger(string cron = "* * * * *", bool? enabled = true, string? data = null)
    {
        var config = new JsonObject { ["cron"] = cron, ["tz"] = "UTC" };
        if (enabled is { } on)
        {
            config["enabled"] = on;
        }

        if (data is not null)
        {
            config["data"] = data;
        }

        return new JsonObject
        {
            ["id"] = "trigger", ["type"] = "scheduled-trigger", ["title"] = "Scheduled trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = config,
        };
    }

    private async Task<ScheduledPassResult> PassAsync(TimeSpan? offset = null)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var polling = new ScheduledTriggerPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), new ScheduledTriggerOptions(), _jobs, new ShiftedClock(offset ?? TimeSpan.Zero), NullLoggerFactory.Instance);
        return await polling.RunOnceAsync(CancellationToken.None);
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        _kit.WithDbAsync(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).OrderBy(e => e.SubmittedAt).ToListAsync());

    private Task<List<string>> AuditAsync(string action, string workflowKey) =>
        _kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && a.Details!.Contains(workflowKey)).Select(a => a.Details ?? "").ToListAsync());

    [Fact]
    public async Task A_due_time_starts_one_run_with_the_fire_time_and_the_starting_data()
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(data: """{ "reportType": "monthly", "copies": 2 }"""));

        await PassAsync();                                 // first sight: schedules the first fire, starts nothing
        Assert.Empty(await RunsAsync(workflowKey));
        await PassAsync(TimeSpan.FromMinutes(2));          // due

        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(ScheduledTriggerUser.ActorId, run.SubmittedBy);
        Assert.StartsWith(ScheduledTriggerKeys.RunKeyPrefix, run.IdempotencyKey, StringComparison.Ordinal);
        using var input = JsonDocument.Parse(run.InputPayload);
        var schedule = input.RootElement.GetProperty("schedule");
        Assert.Equal("* * * * *", schedule.GetProperty("cron").GetString());
        Assert.Equal("UTC", schedule.GetProperty("tz").GetString());
        var scheduledFor = schedule.GetProperty("scheduledFor").GetDateTimeOffset();
        Assert.Equal(ScheduledTriggerKeys.RunKey(scheduledFor), run.IdempotencyKey);
        Assert.Equal(0, scheduledFor.Second);              // a scheduled minute, not the moment the Worker noticed it
        Assert.Equal("monthly", input.RootElement.GetProperty("reportType").GetString());
        Assert.Equal(2, input.RootElement.GetProperty("copies").GetInt32());
        Assert.Contains(run.Id, _jobs.Enqueued);           // queued like any submitted run

        var started = Assert.Single(await AuditAsync(ScheduledTriggerPolling.Actions.ScheduledRunStarted, workflowKey));
        Assert.DoesNotContain("monthly", started, StringComparison.Ordinal); // the starting data is never audited
    }

    /// <summary>ADR 0095: two schedules due in the same minute both run, each from its own step.</summary>
    [Fact]
    public async Task Two_schedules_due_in_the_same_minute_both_start_a_run()
    {
        var workflowKey = await _kit.PublishWithInputsAsync(
            ExecutionTestKit.As(Trigger(data: """{ "report": "a" }"""), "first"), ExecutionTestKit.As(Trigger(data: """{ "report": "b" }"""), "second"));

        await PassAsync();
        await PassAsync(TimeSpan.FromMinutes(2));
        await PassAsync(TimeSpan.FromMinutes(2));

        var starts = await _kit.StartsAsync(workflowKey, "scheduled-trigger");
        Assert.Equal(["first", "second"], starts.Select(s => s.NodeId));
        Assert.Equal(2, starts.Select(s => s.Key).Distinct().Count());
        Assert.Equal(["a", "b"], (await RunsAsync(workflowKey)).Select(r => JsonDocument.Parse(r.InputPayload).RootElement.GetProperty("report").GetString()).Order());
    }

    [Fact]
    public async Task The_same_time_never_starts_a_second_run()
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger());

        await PassAsync();
        await PassAsync(TimeSpan.FromMinutes(2));
        await PassAsync(TimeSpan.FromMinutes(2));          // nothing more is due at this moment

        Assert.Single(await RunsAsync(workflowKey));

        await PassAsync(TimeSpan.FromMinutes(4));          // the next scheduled minute is a new run
        var runs = await RunsAsync(workflowKey);
        Assert.Equal(2, runs.Count);
        Assert.NotEqual(runs[0].IdempotencyKey, runs[1].IdempotencyKey);
    }

    [Fact]
    public async Task A_time_that_is_not_yet_due_starts_nothing()
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(cron: "0 0 1 1 *")); // once a year

        await PassAsync();
        await PassAsync(TimeSpan.FromMinutes(2));

        Assert.Empty(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task A_time_missed_while_no_Worker_ran_is_skipped_not_caught_up()
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger());

        await PassAsync();
        await PassAsync(TimeSpan.FromMinutes(30));         // the due time is long past: rescheduled, not run
        Assert.Empty(await RunsAsync(workflowKey));

        await PassAsync(TimeSpan.FromMinutes(32));         // the next scheduled time runs as usual
        Assert.Single(await RunsAsync(workflowKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task A_trigger_that_is_switched_off_or_has_no_switch_never_fires(bool? enabled)
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(enabled: enabled));

        await PassAsync();
        await PassAsync(TimeSpan.FromMinutes(2));

        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Empty(await _kit.WithDbAsync(db => db.ScheduleWatches.AsNoTracking().Where(w => w.WorkflowKey == workflowKey).ToListAsync()));
    }

    [Fact]
    public async Task A_deactivated_workflow_does_not_fire()
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger());
        await PassAsync();
        var workflowId = await _kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());
        using (var deactivate = await _client.PostAsync(new Uri($"/api/v1/workflows/{workflowId}/deactivate", UriKind.Relative), null))
        {
            Assert.True(deactivate.IsSuccessStatusCode, $"deactivate: {deactivate.StatusCode}");
        }

        await PassAsync(TimeSpan.FromMinutes(2));

        Assert.Empty(await RunsAsync(workflowKey));
    }

    [Fact]
    public async Task Publishing_audits_when_the_Worker_will_start_runs_without_the_starting_data()
    {
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: Trigger(cron: "0 1 * * 1-5", data: """{ "reportType": "secret-looking-value" }"""));

        var published = Assert.Single(await _kit.WithDbAsync(db => db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == "WorkflowPublished" && a.Details!.Contains("scheduledRuns") && a.Details.Contains("0 1 * * 1-5")).Select(a => a.Details!).ToListAsync()));
        using var details = JsonDocument.Parse(published);
        var run = Assert.Single(details.RootElement.GetProperty("scheduledRuns").EnumerateArray());
        Assert.Equal("0 1 * * 1-5", run.GetProperty("cron").GetString());
        Assert.Equal("UTC", run.GetProperty("tz").GetString());
        Assert.DoesNotContain("secret-looking-value", published, StringComparison.Ordinal);
        Assert.NotNull(workflowKey);
    }
}
