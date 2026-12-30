using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.Ingestion;

/// <summary>What one pass did (for logs and tests).</summary>
public sealed record ErpPassResult(int Polled, int Started, int Skipped, int Failed);

/// <summary>
/// The ERP connector's scheduled poll (ADR 0096), run by the Worker only. For every ERP connector with an API connection in the latest published version of
/// an active workflow, when its scheduled time has come and no other Worker holds it:
/// <list type="number">
/// <item>asks the ERP for the list of records with one GET through <see cref="IApiFetch"/> (all the guards of ADR 0017 and 0021, plus the connection's
/// "Allow workflows to read records on a schedule" switch); nothing is ever changed in the ERP;</item>
/// <item>for each record whose key has no run yet: starts ONE run with <c>{ record: { ... } }</c>. NetSuite's list holds only ids, so there each new
/// record is read with one more GET.</item>
/// </list>
/// A failing poll is retried after <see cref="ErpInputOptions.RetryInterval"/> (never later than the next scheduled time); <c>ErpPollFailed</c> is audited
/// once per outage. Paths, filters and record values never go to logs; the audit of a poll holds counts, keys and codes only.
/// </summary>
public sealed partial class ErpPolling(
    IVersoDbContext db, IApiFetch api, ErpInputOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
{
    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, runs }</c>: a poll that started runs (counts only).</summary>
        public const string ErpRecordsReceived = "ErpRecordsReceived";

        /// <summary><c>{ workflowKey, connection, records, reason }</c>: records of a poll that started no run.</summary>
        public const string ErpRecordsSkipped = "ErpRecordsSkipped";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed poll of an outage.</summary>
        public const string ErpPollFailed = "ErpPollFailed";
    }

    /// <summary>Records asked for in one OData list: more than a poll starts, so handled ones at the front don't hide new ones.</summary>
    public const int ODataPage = 200;

    /// <summary>NetSuite's largest page; its list holds only ids.</summary>
    public const int NetSuitePage = 1000;

    /// <summary>A due time older than this, found when no Worker holds the poll, was missed (the Worker was stopped): it is skipped, not caught up.</summary>
    public static readonly TimeSpan MissedAfter = TimeSpan.FromMinutes(5);

    private readonly ILogger _logger = loggers.CreateLogger<ErpPolling>();
    private readonly ErpInputUser _actor = new();

    public async Task<ErpPassResult> RunOnceAsync(CancellationToken ct)
    {
        var counters = new Counters();
        foreach (var step in await InputSteps.FindAsync(db, NodeCatalog.ErpConnector, ErpInputSettings.Parse, ct))
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            var schedule = CronSchedule.Parse(step.Settings.Cron).Schedule;
            var zone = CronSchedule.Zone(step.Settings.TimeZone);
            if (schedule is null || zone is null)
            {
                LogScheduleInvalid(_logger, step.WorkflowKey); // the validator refuses this at publish; a zone this machine doesn't know ends here
                continue;
            }

            if (!await TryTakePollAsync(step, schedule, zone, ct))
            {
                continue; // not due, or another Worker is polling it
            }

            counters.Polled++;
            string? failure;
            var outcome = new PollOutcome();
            try
            {
                failure = await PollAsync(step, zone, outcome, counters, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "erpinput.poll_failed";
                LogPollError(_logger, step.WorkflowKey, ex.GetType().Name);
            }

            await FinishPollAsync(step, schedule, zone, failure, outcome, counters);
        }

        return new ErpPassResult(counters.Polled, counters.Started, counters.Skipped, counters.Failed);
    }

    private sealed class Counters
    {
        public int Polled;
        public int Started;
        public int Skipped;
        public int Failed;
    }

    private sealed class PollOutcome
    {
        public int Started;
        public bool Truncated;
    }

    /// <summary>
    /// Creates the watch row when missing (first due time: the next scheduled time after now), reschedules it when the published schedule or connection
    /// changed, then takes the poll with one conditional update: due, and not held by another Worker.
    /// </summary>
    private async Task<bool> TryTakePollAsync(InputStep<ErpInputSettings> step, CronSchedule schedule, TimeZoneInfo zone, CancellationToken ct)
    {
        var (workflowId, workflowKey, nodeId, settings, _) = step;
        var now = clock.GetUtcNow();
        var watch = await db.ErpWatches.SingleOrDefaultAsync(w => w.WorkflowId == workflowId && w.NodeId == nodeId, ct);
        if (watch is null)
        {
            db.ErpWatches.Add(ErpWatch.Start(workflowId, nodeId, workflowKey, settings.Connection, settings.Schedule, schedule.Next(now, zone)));
            await SaveIgnoringRaceAsync(ct);
            return false; // the first poll waits for the first scheduled time
        }

        var missed = watch.NextDueAt is { } due && due < now - MissedAfter && (watch.LockedUntil is null || watch.LockedUntil < now);
        if (missed || watch.Schedule != settings.Schedule || watch.ConnectionKey != settings.Connection || watch.WorkflowKey != workflowKey)
        {
            // A time missed while no Worker ran is not caught up (as ADR 0025): the next poll is the next scheduled time.
            watch.Reschedule(workflowKey, settings.Connection, settings.Schedule, schedule.Next(now, zone));
            await SaveIgnoringRaceAsync(ct);
            return false;
        }

        db.ChangeTracker.Clear();
        var lockedUntil = now + options.EffectiveLease;
        var taken = await db.ErpWatches
            .Where(w => w.WorkflowId == workflowId && w.NodeId == nodeId && w.NextDueAt != null && w.NextDueAt <= now && (w.LockedUntil == null || w.LockedUntil < now))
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

    private async Task FinishPollAsync(InputStep<ErpInputSettings> step, CronSchedule schedule, TimeZoneInfo zone, string? failure, PollOutcome outcome, Counters counters)
    {
        db.ChangeTracker.Clear(); // a failed save above must not be retried here
        var watch = await db.ErpWatches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, CancellationToken.None);
        var now = clock.GetUtcNow();
        var next = schedule.Next(now, zone);
        if (failure is null)
        {
            watch.Succeed(outcome.Started, outcome.Truncated, now, next);
        }
        else
        {
            counters.Failed++;
            LogPollFailed(_logger, step.WorkflowKey, failure);
            var retry = now + options.EffectiveRetryInterval;
            if (watch.Fail(failure, now, next is { } n && n < retry ? n : retry))
            {
                Audit(Actions.ErpPollFailed, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection = step.Settings.Connection, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Null when the poll succeeded, otherwise its code. Runs already started stand, and are audited, also when a later record fails the poll.</summary>
    private async Task<string?> PollAsync(InputStep<ErpInputSettings> step, TimeZoneInfo zone, PollOutcome outcome, Counters counters, CancellationToken ct)
    {
        var (workflowId, workflowKey, nodeId, settings, siblings) = step;
        var stopAt = clock.GetUtcNow() + (options.EffectiveLease / 2);
        var token = new ApiTokenHolder(); // one sign-in for the whole poll
        var listed = await api.RunAsync(ListRequest(settings, zone) with { Token = token }, ct);
        if (!listed.Ok)
        {
            return listed.Code;
        }

        if (listed.Body is not { } body)
        {
            return listed.HttpStatus == 404 ? "erpinput.path_not_found" : "erpinput.list_not_found";
        }

        if (ErpRecords.List(settings.System, body, settings.ListPath) is not { } records)
        {
            return "erpinput.list_not_found";
        }

        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
        void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

        // Each record's run key; records without a usable key are skipped (counted by reason, never the value).
        var candidates = new List<(string RunKey, JsonElement Record, IReadOnlyList<string> Key)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (ErpRecords.Key(record, settings.Keys) is not { } key)
            {
                Skip("record.key_unusable");
                continue;
            }

            var runKey = ErpInputKeys.RunKey(settings.Connection, settings.Path, settings.Keys, key);
            if (seen.Add(runKey))
            {
                candidates.Add((runKey, record, key)); // a key repeated in one answer starts one run
            }
        }

        if (records.Count > 0 && candidates.Count == 0)
        {
            return "erpinput.key_fields_missing"; // not one record has them: a mistyped name, not odd records
        }

        // A key a sibling step ran already gets this step's own suffix (ADR 0095).
        var taken = await InputRunKeys.TakenBySiblingsAsync(db, workflowId, [.. candidates.Select(c => c.RunKey)], siblings, ct);
        candidates = [.. candidates.Select(c => taken.Contains(c.RunKey) ? c with { RunKey = InputRunKeys.ForStep(c.RunKey, nodeId) } : c)];
        var keyList = candidates.Select(c => c.RunKey).ToList();
        var existing = (await db.Executions.AsNoTracking()
                .Where(e => e.WorkflowId == workflowId && keyList.Contains(e.IdempotencyKey))
                .Select(e => e.IdempotencyKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var waiting = candidates.Where(c => !existing.Contains(c.RunKey)).ToList();
        outcome.Truncated = ErpRecords.HasMore(body) || (settings.IsOData && records.Count >= ODataPage);

        string? failure = null;
        try
        {
            foreach (var (runKey, listedRecord, key) in waiting)
            {
                ct.ThrowIfCancellationRequested();
                if (outcome.Started >= Math.Clamp(settings.MaxRecords, 1, ErpInputSettings.DefaultMaxRecords) || clock.GetUtcNow() >= stopAt)
                {
                    outcome.Truncated = true; // the rest wait for the next scheduled time
                    break;
                }

                var record = listedRecord;
                if (settings.System == ErpInputSettings.NetSuite)
                {
                    var read = await api.RunAsync(RecordRequest(settings, key[0]) with { Token = token }, ct);
                    if (!read.Ok)
                    {
                        failure = read.Code;
                        break;
                    }

                    if (read.Body is not { ValueKind: JsonValueKind.Object } full)
                    {
                        Skip("record.not_found"); // deleted since it was listed
                        continue;
                    }

                    record = full;
                }

                using var payload = ErpRecords.Payload(settings.System, record);
                if (payload is null)
                {
                    Skip("record.value_unsupported");
                    continue;
                }

                var (created, problem) = await StartRunAsync(workflowKey, nodeId, runKey, payload, ct);
                if (problem is not null)
                {
                    failure = problem;
                    break;
                }

                if (created)
                {
                    outcome.Started++;
                    counters.Started++;
                }
            }
        }
        finally
        {
            // Also when something above threw: the runs that started did start.
            if (outcome.Started > 0)
            {
                Audit(Actions.ErpRecordsReceived, workflowId, new { workflowKey, connection = settings.Connection, runs = outcome.Started });
            }

            foreach (var (reason, count) in skipped)
            {
                counters.Skipped += count;
                Audit(Actions.ErpRecordsSkipped, workflowId, new { workflowKey, connection = settings.Connection, records = count, reason });
            }

            if (outcome.Started > 0 || skipped.Count > 0)
            {
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }

        return failure;
    }

    /// <summary>The GET that lists the records, with the filter and the page size in the system's own words.</summary>
    internal ApiFetchRequest ListRequest(ErpInputSettings settings, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var query = ErpRequestText.ParseQuery(settings.Query, settings.System).Items
            .Select(q => new KeyValuePair<string, string>(q.Key, ErpRequestText.Resolve(q.Value, today)))
            .ToList();
        var filter = ErpRequestText.Resolve(settings.Filter, today).ReplaceLineEndings(" ");
        if (settings.IsOData)
        {
            query.Add(new("$top", $"{ODataPage}"));
        }
        else if (settings.System == ErpInputSettings.NetSuite)
        {
            query.Add(new("limit", $"{NetSuitePage}"));
        }

        if (filter.Length > 0 && (settings.IsOData || settings.System == ErpInputSettings.NetSuite))
        {
            query.Add(new(settings.IsOData ? "$filter" : "q", filter));
        }

        return Request(settings, settings.Path, query);
    }

    /// <summary>NetSuite: the GET of one record, by the id its list gave.</summary>
    private static ApiFetchRequest RecordRequest(ErpInputSettings settings, string id) =>
        Request(settings, $"{settings.Path.TrimEnd('/')}/{Uri.EscapeDataString(id)}", settings.IncludeLines ? [new("expandSubResources", "true")] : []);

    private static ApiFetchRequest Request(ErpInputSettings settings, string path, IReadOnlyList<KeyValuePair<string, string>> query) =>
        new(settings.Connection, path, query, ApiFetchService.MaxScheduledResponseBytes, TimeSpan.FromSeconds(settings.TimeoutSeconds)) { Scheduled = true };

    /// <summary>Submits one run. Not created when another Worker started it at the same moment (its run stands).</summary>
    private async Task<(bool Created, string? Problem)> StartRunAsync(string workflowKey, string nodeId, string runKey, JsonDocument payload, CancellationToken ct)
    {
        var executions = new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            submitted = await executions.SubmitAsync(workflowKey, runKey, runKey[ErpInputKeys.RunKeyPrefix.Length..], new SubmitExecutionRequest(payload.RootElement), ct, startType: NodeCatalog.ErpConnector, startNode: nodeId);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return (false, null);
        }

        if (submitted.IsSuccess)
        {
            return (submitted.Value!.Created, null);
        }

        db.ChangeTracker.Clear();
        return submitted.Error!.Code switch
        {
            "execution.idempotency_conflict" => (false, null), // started meanwhile with the record's earlier values; that run stands
            "workflow.inactive" or "workflow.not_published" => (false, "erpinput.workflow_unavailable"),
            _ => (false, "erpinput.run_not_started"),
        };
    }

    private void Audit(string action, Guid workflowId, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, "Workflow", workflowId.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "ERP connector poll for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "ERP connector poll for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ERP connector of workflow {WorkflowKey} has a schedule this Worker can't evaluate (cron or time zone); it is not polled")]
    private static partial void LogScheduleInvalid(ILogger logger, string workflowKey);
}
