using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;
using Verso.Domain.Workflows;

namespace Verso.Application.Ingestion;

/// <summary>What one pass did (for logs and tests).</summary>
public sealed record DatabasePassResult(int Polled, int Started, int Skipped, int Failed);

/// <summary>
/// The Database query input's scheduled poll (ADR 0025), run by the Worker only. For every active workflow whose latest published version starts with a
/// Database query input that names a database connection, when its scheduled time has come and no other Worker holds it:
/// <list type="number">
/// <item>runs the step's SELECT through <see cref="IDatabaseQuery"/> (SqlGuard, read-only and rolled back, row / time / size caps; no parameters);</item>
/// <item>for each row whose key column holds a usable value and whose run key (<c>dbrow:&lt;32 hex&gt;</c>, from the connection, key column and key value)
/// has no run yet: starts ONE run with <c>{ row: { ... } }</c>.</item>
/// </list>
/// A failing poll is retried after <see cref="DatabaseInputOptions.RetryInterval"/> (never later than the next scheduled time); <c>DatabasePollFailed</c> is
/// audited once per outage. Row values never go to logs or audit: only counts, keys and codes.
/// </summary>
public sealed partial class DatabasePolling(
    IVersoDbContext db, IDatabaseQuery query, DatabaseInputOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
{
    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, runs }</c>: a poll that started runs (counts only).</summary>
        public const string DatabaseRowsReceived = "DatabaseRowsReceived";

        /// <summary><c>{ workflowKey, connection, rows, reason }</c>: rows of a poll that started no run (a null or unusable key, a value that can't be data).</summary>
        public const string DatabaseRowsSkipped = "DatabaseRowsSkipped";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed poll of an outage.</summary>
        public const string DatabasePollFailed = "DatabasePollFailed";
    }

    private static readonly JsonSerializerOptions RowJson = new(JsonSerializerDefaults.Web);

    /// <summary>A due time older than this, found when no Worker holds the poll, was missed (the Worker was stopped): it is skipped, not caught up.</summary>
    public static readonly TimeSpan MissedAfter = TimeSpan.FromMinutes(5);

    private readonly ILogger _logger = loggers.CreateLogger<DatabasePolling>();
    private readonly DatabaseInputUser _actor = new();

    public async Task<DatabasePassResult> RunOnceAsync(CancellationToken ct)
    {
        var counters = new Counters();
        foreach (var (workflowId, workflowKey, settings) in await InputWorkflowsAsync(ct))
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

            if (!await TryTakePollAsync(workflowId, workflowKey, settings, schedule, zone, ct))
            {
                continue; // not due, or another Worker is polling it
            }

            counters.Polled++;
            string? failure = null;
            var outcome = new PollOutcome(0, false);
            try
            {
                outcome = await PollAsync(workflowId, workflowKey, settings, counters, ct);
            }
            catch (DatabaseInputException ex)
            {
                failure = ex.Code;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "dbinput.poll_failed";
                LogPollError(_logger, workflowKey, ex.GetType().Name);
            }

            await FinishPollAsync(workflowId, workflowKey, settings.Connection, schedule, zone, failure, outcome, counters);
        }

        return new DatabasePassResult(counters.Polled, counters.Started, counters.Skipped, counters.Failed);
    }

    private sealed class Counters
    {
        public int Polled;
        public int Started;
        public int Skipped;
        public int Failed;
    }

    private sealed record PollOutcome(int Started, bool Truncated);

    private sealed class DatabaseInputException(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    /// <summary>Active workflows whose latest published version starts with a Database query input that names a connection.</summary>
    private async Task<List<(Guid WorkflowId, string WorkflowKey, DatabaseInputSettings Settings)>> InputWorkflowsAsync(CancellationToken ct)
    {
        var marker = $"\"{NodeCatalog.DatabaseQuery}\"";
        var latest = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published
                        && v.VersionNumber == db.WorkflowVersions.Where(o => o.WorkflowId == v.WorkflowId && o.Status == WorkflowVersionStatus.Published).Max(o => o.VersionNumber)
                        && v.Definition.Contains(marker))
            .Join(db.Workflows.AsNoTracking().Where(w => w.IsActive), v => v.WorkflowId, w => w.Id, (v, w) => new { v.WorkflowId, w.Key, v.Definition })
            .ToListAsync(ct);

        var result = new List<(Guid, string, DatabaseInputSettings)>();
        foreach (var row in latest)
        {
            if (DatabaseInputNodes.StartStep(row.Definition) is { } node && DatabaseInputSettings.Parse(node.Config) is { } settings)
            {
                result.Add((row.WorkflowId, row.Key, settings));
            }
        }

        return result;
    }

    /// <summary>
    /// Creates the watch row when missing (first due time: the next scheduled time after now), reschedules it when the published schedule or connection
    /// changed, then takes the poll with one conditional update: due, and not held by another Worker.
    /// </summary>
    private async Task<bool> TryTakePollAsync(Guid workflowId, string workflowKey, DatabaseInputSettings settings, CronSchedule schedule, TimeZoneInfo zone, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var watch = await db.DatabaseWatches.SingleOrDefaultAsync(w => w.WorkflowId == workflowId, ct);
        if (watch is null)
        {
            db.DatabaseWatches.Add(DatabaseWatch.Start(workflowId, workflowKey, settings.Connection, settings.Schedule, schedule.Next(now, zone)));
            await SaveIgnoringRaceAsync(ct);
            return false; // the first poll waits for the first scheduled time
        }

        var missed = watch.NextDueAt is { } due && due < now - MissedAfter && (watch.LockedUntil is null || watch.LockedUntil < now);
        if (missed || watch.Schedule != settings.Schedule || watch.ConnectionKey != settings.Connection || watch.WorkflowKey != workflowKey)
        {
            // A time missed while no Worker ran is not caught up (ADR 0025): the next poll is the next scheduled time.
            watch.Reschedule(workflowKey, settings.Connection, settings.Schedule, schedule.Next(now, zone));
            await SaveIgnoringRaceAsync(ct);
            return false;
        }

        db.ChangeTracker.Clear();
        var lockedUntil = now + options.Lease;
        var taken = await db.DatabaseWatches
            .Where(w => w.WorkflowId == workflowId && w.NextDueAt != null && w.NextDueAt <= now && (w.LockedUntil == null || w.LockedUntil < now))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct);
        return taken == 1;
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

    private async Task FinishPollAsync(
        Guid workflowId, string workflowKey, string connectionKey, CronSchedule schedule, TimeZoneInfo zone, string? failure, PollOutcome outcome, Counters counters)
    {
        db.ChangeTracker.Clear(); // a failed save above must not be retried here
        var watch = await db.DatabaseWatches.SingleAsync(w => w.WorkflowId == workflowId, CancellationToken.None);
        var now = clock.GetUtcNow();
        var next = schedule.Next(now, zone);
        if (failure is null)
        {
            watch.Succeed(outcome.Started, outcome.Truncated, now, next);
        }
        else
        {
            counters.Failed++;
            LogPollFailed(_logger, workflowKey, failure);
            var retry = now + options.EffectiveRetryInterval;
            if (watch.Fail(failure, now, next is { } n && n < retry ? n : retry))
            {
                Audit(Actions.DatabasePollFailed, "Workflow", workflowId, new { workflowKey, connection = connectionKey, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<PollOutcome> PollAsync(Guid workflowId, string workflowKey, DatabaseInputSettings settings, Counters counters, CancellationToken ct)
    {
        var read = await query.RunAsync(
            new DatabaseQueryRequest(settings.Connection, settings.Sql, new Dictionary<string, object?>(), settings.MaxRows, TimeSpan.FromSeconds(settings.TimeoutSeconds)), ct);
        if (!read.Ok)
        {
            throw new DatabaseInputException(read.Code!);
        }

        if (!read.Columns.Contains(settings.KeyColumn, StringComparer.Ordinal))
        {
            throw new DatabaseInputException("dbinput.key_column_missing");
        }

        // Each row's run key; rows without a usable key are skipped (counted by reason, never the value).
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
        var candidates = new List<(string RunKey, IReadOnlyDictionary<string, object?> Row)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in read.Rows)
        {
            if (DatabaseInputKeys.Text(row.GetValueOrDefault(settings.KeyColumn)) is not { } key)
            {
                Skip(skipped, "row.key_unusable");
                continue;
            }

            var runKey = DatabaseInputKeys.RunKey(settings.Connection, settings.KeyColumn, key);
            if (seen.Add(runKey))
            {
                candidates.Add((runKey, row)); // a key repeated in one result starts one run
            }
        }

        var keyList = candidates.Select(c => c.RunKey).ToList();
        var existing = keyList.Count == 0
            ? []
            : (await db.Executions.AsNoTracking()
                .Where(e => e.WorkflowId == workflowId && keyList.Contains(e.IdempotencyKey))
                .Select(e => e.IdempotencyKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var started = 0;
        foreach (var (runKey, row) in candidates.Where(c => !existing.Contains(c.RunKey)))
        {
            ct.ThrowIfCancellationRequested();
            if (Payload(row) is not { } payload)
            {
                Skip(skipped, "row.value_unsupported");
                continue;
            }

            using (payload)
            {
                if (await StartRunAsync(workflowKey, runKey, payload, ct))
                {
                    started++;
                    counters.Started++;
                }
            }
        }

        if (started > 0)
        {
            Audit(Actions.DatabaseRowsReceived, "Workflow", workflowId, new { workflowKey, connection = settings.Connection, runs = started });
        }

        foreach (var (reason, count) in skipped)
        {
            counters.Skipped += count;
            Audit(Actions.DatabaseRowsSkipped, "Workflow", workflowId, new { workflowKey, connection = settings.Connection, rows = count, reason });
        }

        if (started > 0 || skipped.Count > 0)
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return new PollOutcome(started, read.Truncated);
    }

    private static void Skip(Dictionary<string, int> skipped, string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

    /// <summary><c>{ row: { column: value, ... } }</c>, serialised as the Query database step merges rows; null when a value can't be JSON or the row is too large.</summary>
    internal static JsonDocument? Payload(IReadOnlyDictionary<string, object?> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        try
        {
            var text = new JsonObject { ["row"] = JsonSerializer.SerializeToNode(row, RowJson) }.ToJsonString();
            return text.Length <= ExecutionService.MaxDataChars ? JsonDocument.Parse(text) : null;
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Submits one run. False when another Worker started it at the same moment (its run stands).</summary>
    private async Task<bool> StartRunAsync(string workflowKey, string runKey, JsonDocument payload, CancellationToken ct)
    {
        var executions = new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            submitted = await executions.SubmitAsync(workflowKey, runKey, runKey[DatabaseInputKeys.RunKeyPrefix.Length..], new SubmitExecutionRequest(payload.RootElement), ct, startType: NodeCatalog.DatabaseQuery);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }

        if (!submitted.IsSuccess)
        {
            db.ChangeTracker.Clear();
            if (submitted.Error!.Code == "execution.idempotency_conflict")
            {
                return false; // started meanwhile with the row's earlier values; that run stands
            }

            throw new DatabaseInputException(submitted.Error.Code is "workflow.inactive" or "workflow.not_published" ? "dbinput.workflow_unavailable" : "dbinput.run_not_started");
        }

        return submitted.Value!.Created;
    }

    private void Audit(string action, string entityType, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, entityType, id.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database input poll for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database input poll for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database input of workflow {WorkflowKey} has a schedule this Worker can't evaluate (cron or time zone); it is not polled")]
    private static partial void LogScheduleInvalid(ILogger logger, string workflowKey);
}
