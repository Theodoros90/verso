using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;
using Verso.Domain.Workflows;

namespace Verso.Application.Ingestion;

/// <summary>What one pass did (for logs and tests).</summary>
public sealed record ScheduledPassResult(int Fired, int Started, int Failed);

/// <summary>
/// The Scheduled trigger (ADR 0026), run by the Worker only. For every active workflow whose latest published version starts with an enabled
/// Scheduled trigger, when its scheduled time has come and no other Worker holds it, starts ONE run (run key <c>sched:&lt;yyyyMMddHHmm&gt;</c>) with
/// <c>{ schedule: { scheduledFor, cron, tz }, ...starting data }</c>. A run that can't be started is retried for the same time. Missed times are not
/// caught up. Starting data never goes to logs or audit.
/// </summary>
public sealed partial class ScheduledTriggerPolling(
    IVersoDbContext db, ScheduledTriggerOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
{
    public static class Actions
    {
        /// <summary><c>{ workflowKey, scheduledFor }</c>: a run was started for a scheduled time.</summary>
        public const string ScheduledRunStarted = "ScheduledRunStarted";

        /// <summary><c>{ workflowKey, scheduledFor, code }</c>: the first failed fire of an outage.</summary>
        public const string ScheduledRunFailed = "ScheduledRunFailed";
    }

    /// <summary>A due time older than this, found when no Worker holds it, was missed (the Worker was stopped): it is skipped, not caught up.</summary>
    public static readonly TimeSpan MissedAfter = TimeSpan.FromMinutes(5);

    private readonly ILogger _logger = loggers.CreateLogger<ScheduledTriggerPolling>();
    private readonly ScheduledTriggerUser _actor = new();

    public async Task<ScheduledPassResult> RunOnceAsync(CancellationToken ct)
    {
        int fired = 0, started = 0, failed = 0;
        foreach (var (workflowId, workflowKey, settings) in await ScheduledWorkflowsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            var schedule = CronSchedule.Parse(settings.Cron).Schedule;
            var zone = CronSchedule.Zone(settings.TimeZone);
            if (schedule is null || zone is null)
            {
                LogScheduleInvalid(_logger, workflowKey); // the validator refuses this at publish; a zone this machine doesn't know ends here
                continue;
            }

            if (await TryTakeFireAsync(workflowId, workflowKey, settings, schedule, zone, ct) is not { } firedFor)
            {
                continue; // not due, or another Worker has it
            }

            fired++;
            string? failure = null;
            try
            {
                if (await StartRunAsync(workflowId, workflowKey, settings, firedFor, ct))
                {
                    started++;
                }
            }
            catch (ScheduledTriggerException ex)
            {
                failure = ex.Code;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "schedule.run_not_started";
                LogError(_logger, workflowKey, ex.GetType().Name);
            }

            if (failure is not null)
            {
                failed++;
                LogFireFailed(_logger, workflowKey, failure);
            }

            await FinishFireAsync(workflowId, workflowKey, schedule, zone, firedFor, failure);
        }

        return new ScheduledPassResult(fired, started, failed);
    }

    private sealed class ScheduledTriggerException(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    /// <summary>Active workflows whose latest published version starts with an enabled Scheduled trigger.</summary>
    private async Task<List<(Guid WorkflowId, string WorkflowKey, ScheduledTriggerSettings Settings)>> ScheduledWorkflowsAsync(CancellationToken ct)
    {
        var marker = $"\"{NodeCatalog.ScheduledTrigger}\"";
        var latest = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published
                        && v.VersionNumber == db.WorkflowVersions.Where(o => o.WorkflowId == v.WorkflowId && o.Status == WorkflowVersionStatus.Published).Max(o => o.VersionNumber)
                        && v.Definition.Contains(marker))
            .Join(db.Workflows.AsNoTracking().Where(w => w.IsActive), v => v.WorkflowId, w => w.Id, (v, w) => new { v.WorkflowId, w.Key, v.Definition })
            .ToListAsync(ct);

        var result = new List<(Guid, string, ScheduledTriggerSettings)>();
        foreach (var row in latest)
        {
            if (ScheduledTriggerNodes.StartStep(row.Definition) is { } node && ScheduledTriggerSettings.Parse(node.Config) is { } settings)
            {
                result.Add((row.WorkflowId, row.Key, settings));
            }
        }

        return result;
    }

    /// <summary>
    /// Creates the watch row when missing (first fire: the next scheduled time after now), reschedules it when the published schedule changed or a
    /// time was missed, then takes the fire with one conditional update: due, and not held by another Worker. Returns the scheduled time to fire for.
    /// </summary>
    private async Task<DateTimeOffset?> TryTakeFireAsync(
        Guid workflowId, string workflowKey, ScheduledTriggerSettings settings, CronSchedule schedule, TimeZoneInfo zone, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var watch = await db.ScheduleWatches.SingleOrDefaultAsync(w => w.WorkflowId == workflowId, ct);
        if (watch is null)
        {
            db.ScheduleWatches.Add(ScheduleWatch.Start(workflowId, workflowKey, settings.Schedule, schedule.Next(now, zone)));
            await SaveIgnoringRaceAsync(ct);
            return null; // the first fire waits for the first scheduled time
        }

        var missed = watch.NextDueAt is { } due && due < now - MissedAfter && (watch.LockedUntil is null || watch.LockedUntil < now);
        if (missed || watch.Schedule != settings.Schedule || watch.WorkflowKey != workflowKey)
        {
            // A time missed while no Worker ran is not caught up (ADR 0026): the next fire is the next scheduled time.
            watch.Reschedule(workflowKey, settings.Schedule, schedule.Next(now, zone));
            await SaveIgnoringRaceAsync(ct);
            return null;
        }

        var firedFor = watch.RetryOf ?? watch.NextDueAt;
        db.ChangeTracker.Clear();
        var lockedUntil = now + options.Lease;
        var taken = await db.ScheduleWatches
            .Where(w => w.WorkflowId == workflowId && w.NextDueAt != null && w.NextDueAt <= now && (w.LockedUntil == null || w.LockedUntil < now))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct);
        return taken == 1 ? firedFor : null;
    }

    private async Task SaveIgnoringRaceAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // another Worker created or changed it at the same moment
        }

        db.ChangeTracker.Clear();
    }

    private async Task FinishFireAsync(Guid workflowId, string workflowKey, CronSchedule schedule, TimeZoneInfo zone, DateTimeOffset firedFor, string? failure)
    {
        db.ChangeTracker.Clear(); // a failed save above must not be retried here
        var watch = await db.ScheduleWatches.SingleAsync(w => w.WorkflowId == workflowId, CancellationToken.None);
        var now = clock.GetUtcNow();
        var next = schedule.Next(now, zone);
        if (failure is null)
        {
            watch.Succeed(now, next);
        }
        else if (watch.Fail(failure, firedFor, now, now + options.EffectiveRetryInterval, next))
        {
            Audit(Actions.ScheduledRunFailed, workflowId, new { workflowKey, scheduledFor = firedFor.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), code = failure });
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Starts the run for a scheduled time. False when another Worker (or an earlier try) already started it: that run stands.</summary>
    private async Task<bool> StartRunAsync(Guid workflowId, string workflowKey, ScheduledTriggerSettings settings, DateTimeOffset firedFor, CancellationToken ct)
    {
        var (data, _) = ScheduledTriggerSettings.ParseData(settings.Data);
        if (data is null)
        {
            throw new ScheduledTriggerException("schedule.data_invalid"); // the validator refuses this at publish
        }

        var scheduledFor = firedFor.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var payload = new JsonObject { [ScheduledTriggerSettings.ReservedKey] = new JsonObject { ["scheduledFor"] = scheduledFor, ["cron"] = settings.Cron, ["tz"] = settings.TimeZone } };
        foreach (var (name, value) in data.ToList())
        {
            data.Remove(name);
            payload[name] = value;
        }

        var text = payload.ToJsonString();
        if (text.Length > ExecutionService.MaxDataChars)
        {
            throw new ScheduledTriggerException("schedule.data_invalid");
        }

        using var document = JsonDocument.Parse(text);
        var runKey = ScheduledTriggerKeys.RunKey(firedFor);
        var executions = new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            submitted = await executions.SubmitAsync(workflowKey, runKey, runKey[ScheduledTriggerKeys.RunKeyPrefix.Length..], new SubmitExecutionRequest(document.RootElement), ct, startType: NodeCatalog.ScheduledTrigger);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false; // another Worker started it at the same moment
        }

        if (!submitted.IsSuccess)
        {
            db.ChangeTracker.Clear();
            if (submitted.Error!.Code == "execution.idempotency_conflict")
            {
                return false;
            }

            throw new ScheduledTriggerException(submitted.Error.Code is "workflow.inactive" or "workflow.not_published" ? "schedule.workflow_unavailable" : "schedule.run_not_started");
        }

        if (!submitted.Value!.Created)
        {
            return false;
        }

        Audit(Actions.ScheduledRunStarted, workflowId, new { workflowKey, scheduledFor });
        await db.SaveChangesAsync(CancellationToken.None);
        return true;
    }

    private void Audit(string action, Guid workflowId, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, "Workflow", workflowId.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled run of workflow {WorkflowKey} could not be started: {Code}")]
    private static partial void LogFireFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled run of workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled trigger of workflow {WorkflowKey} has a schedule this Worker can't evaluate (cron or time zone); it is not fired")]
    private static partial void LogScheduleInvalid(ILogger logger, string workflowKey);
}
