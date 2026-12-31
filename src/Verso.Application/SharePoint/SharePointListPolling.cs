using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Application.Mail;
using Verso.Application.Sftp;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.SharePoint;

/// <summary>The settings of a SharePoint list input (ADR 0097, stage 3), read from its config.</summary>
public sealed record SharePointListSettings(
    string Connection, string Site, string List, string Columns, IReadOnlyList<SharePointCondition> Conditions, bool RunExisting, string Cron, string TimeZone)
{
    /// <summary>The cron and the time zone as one text, so the Worker sees when a published schedule changed.</summary>
    public string Schedule => $"{Cron} | {TimeZone}";

    public static SharePointListSettings Parse(JsonElement config) => new(
        Text(config, "connection"), SharePointRules.NormaliseSite(Text(config, "site")) ?? Text(config, "site"), Text(config, "list"), Text(config, "columns"),
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("filter", out var filter) && filter.ValueKind == JsonValueKind.Array
            ? [.. filter.EnumerateArray().Select(c => new SharePointCondition(Text(c, "column"), Text(c, "comparison"), Text(c, "type"), Text(c, "value")))]
            : [],
        Text(config, "existing") == SharePointInputSettings.ExistingRun, Text(config, "cron"), Text(config, "tz") is { Length: > 0 } tz ? tz : "UTC");

    /// <summary>The design-time problems of the step apart from its schedule, as (setting, message). Empty required settings are the schema's to report.</summary>
    public IEnumerable<(string Field, string Message)> Problems()
    {
        foreach (var problem in SharePointRules.SourceProblems(Site, "", ""))
        {
            yield return problem;
        }

        if (List.Length > 0 && !SharePointListRules.IsValidList(List))
        {
            yield return ("list", "Enter the list's name as SharePoint shows it, such as Loan requests.");
        }

        if (Columns.Length > 0 && SharePointListRules.ParseColumns(Columns).Problem is { } columnsProblem)
        {
            yield return ("columns", columnsProblem);
        }

        if (Conditions.Count > SharePointListRules.MaxConditions)
        {
            yield return ("filter", $"At most {SharePointListRules.MaxConditions} conditions.");
        }

        for (var i = 0; i < Conditions.Count; i++)
        {
            if (SharePointListRules.ConditionProblem(Conditions[i]) is { } problem)
            {
                yield return ($"filter[{i}].{problem.Field}", problem.Message);
            }
        }
    }

    /// <summary>Whether the Worker can poll with these settings: nothing missing and no problem.</summary>
    public bool CanPoll => Connection.Length > 0 && Site.Length > 0 && List.Length > 0 && Columns.Length > 0 && Cron.Length > 0 && !Problems().Any();

    /// <summary>
    /// A fingerprint of what is read: the list and the filter. A changed filter is another source: the items it matches then are "already there", so widening
    /// it can't start runs for years of old items.
    /// </summary>
    public string SourceKey => SharePointFolderPolling.Hash("list", Site.ToLowerInvariant(), List.ToLowerInvariant(), SharePointListRules.Filter(Conditions));

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>The identity recorded on runs started from a SharePoint list.</summary>
public sealed class SharePointListUser : ICurrentUser
{
    public const string ActorId = "verso.sharepoint-list";
    public const string ActorName = "SharePoint list";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>
/// The SharePoint list input's scheduled poll (ADR 0097, point 5), run by the Worker only: at the times of the step's cron, when no other Worker holds it,
/// checks the connection and the site, asks for the ids of the matching items and starts one run per item it hasn't dealt with, reading that item's chosen
/// columns only then. <c>ingestion.SharePointItems</c> remembers the items, each row saved together with its run. A time missed while no Worker ran is not
/// caught up (as ADR 0025), and nothing is lost by it: the next check finds the same items. Item values, the filter and tokens never go to logs.
/// </summary>
public sealed partial class SharePointListPolling(
    IVersoDbContext db, ISecretProtector secrets, ISharePointClient client, SharePointInputOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
{
    public const string RunKeyPrefix = "spitem:";

    /// <summary>The run data's key for the item.</summary>
    public const string DataKey = "item";

    /// <summary>Runs started per check; the rest of the new items wait for the next one.</summary>
    public const int MaxRunsPerPoll = 100;

    /// <summary>The most items the filter may match; more fails the check instead of missing items.</summary>
    public const int MaxItems = 5000;

    /// <summary>After a failed check the next try comes this much later, never after the next scheduled time.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MaxPause = TimeSpan.FromHours(24);

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, started }</c> per check that started runs: counts only.</summary>
        public const string ItemsReceived = "SharePointItemsReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: an item that started no run.</summary>
        public const string ItemRejected = "SharePointItemRejected";
    }

    private readonly ILogger _logger = loggers.CreateLogger<SharePointListPolling>();
    private readonly SharePointListUser _actor = new();

    public async Task<SftpPassResult> RunOnceAsync(CancellationToken ct)
    {
        int polled = 0, started = 0, rejected = 0, failed = 0;
        foreach (var step in await InputSteps.FindAsync(db, NodeCatalog.SharePointList, SharePointListSettings.Parse, ct))
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            if (!step.Settings.CanPoll)
            {
                continue; // not pollable as saved
            }

            if (CronSchedule.Parse(step.Settings.Cron).Schedule is not { } schedule || CronSchedule.Zone(step.Settings.TimeZone) is not { } zone)
            {
                LogScheduleInvalid(_logger, step.WorkflowKey); // the validator refuses this at publish; a zone this machine doesn't know ends here
                continue;
            }

            if (!await TryTakePollAsync(step, schedule, zone, ct))
            {
                continue; // not due, or another Worker is checking it
            }

            polled++;
            var tally = new Tally();
            string? failure = null;
            TimeSpan? pause = null;
            try
            {
                failure = await PollAsync(step, tally, ct);
            }
            catch (SharePointException ex)
            {
                (failure, pause) = (ex.Code, ex.RetryAfter);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "sharepoint.poll_failed";
                LogPollError(_logger, step.WorkflowKey, ex.GetType().Name);
            }

            await FinishPollAsync(step, schedule, zone, tally, failure, pause);
            started += tally.Started;
            rejected += tally.Rejected;
            failed += failure is null ? 0 : 1;
        }

        return new SftpPassResult(polled, started, rejected, failed);
    }

    private sealed class Tally
    {
        public int Started;
        public int Rejected;
    }

    /// <summary>
    /// Creates the watch row when missing and recomputes the due time when the schedule changed or was missed (the first check waits for a scheduled time),
    /// then takes the check with one conditional update.
    /// </summary>
    private async Task<bool> TryTakePollAsync(InputStep<SharePointListSettings> step, CronSchedule schedule, TimeZoneInfo zone, CancellationToken ct)
    {
        var (workflowId, workflowKey, nodeId, settings, _) = step;
        var now = clock.GetUtcNow();
        var watch = await db.SharePointWatches.SingleOrDefaultAsync(w => w.WorkflowId == workflowId && w.NodeId == nodeId, ct);
        var held = watch?.LockedUntil >= now;
        var missed = watch?.NextDueAt < now - ErpPolling.MissedAfter && !held;
        if (watch is null || missed || watch.Schedule != settings.Schedule)
        {
            if (watch is null)
            {
                watch = SharePointWatch.Start(workflowId, nodeId, workflowKey, settings.Connection);
                db.SharePointWatches.Add(watch);
            }

            watch.Plan(settings.Schedule, schedule.Next(now, zone));
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // another Worker created it at the same moment
            }

            db.ChangeTracker.Clear();
            return false;
        }

        db.ChangeTracker.Clear();
        var lockedUntil = now + options.Lease;
        return await db.SharePointWatches
            .Where(w => w.WorkflowId == workflowId && w.NodeId == nodeId && w.NextDueAt != null && w.NextDueAt <= now && (w.LockedUntil == null || w.LockedUntil < now))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct) == 1;
    }

    private async Task FinishPollAsync(InputStep<SharePointListSettings> step, CronSchedule schedule, TimeZoneInfo zone, Tally tally, string? failure, TimeSpan? pause)
    {
        db.ChangeTracker.Clear();
        var watch = await db.SharePointWatches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, CancellationToken.None);
        var now = clock.GetUtcNow();
        var next = schedule.Next(now, zone);
        var connection = step.Settings.Connection;
        if (tally.Started > 0)
        {
            Audit(Actions.ItemsReceived, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection, started = tally.Started });
        }

        if (failure is null)
        {
            watch.Succeed(connection, tally.Started, now);
        }
        else
        {
            LogPollFailed(_logger, step.WorkflowKey, failure);
            DateTimeOffset? notBefore = pause is { } p ? now + (p > MaxPause ? MaxPause : p) : null;
            if (watch.Fail(connection, failure, tally.Started, notBefore, now))
            {
                Audit(SharePointFolderPolling.Actions.PollFailed, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection, code = failure });
            }

            var retry = now + RetryInterval;
            next = next is { } n && n < retry ? n : retry;
            next = notBefore > next ? notBefore : next; // never before SharePoint said
        }

        watch.Plan(step.Settings.Schedule, next);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>One check of the list. Returns the code of an item that could not be read while the others were (it is tried again next time), or null.</summary>
    private async Task<string?> PollAsync(InputStep<SharePointListSettings> step, Tally tally, CancellationToken ct)
    {
        var settings = step.Settings;
        var stopAt = clock.GetUtcNow() + (options.Lease / 2);
        var connection = await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        await using var session = await client.OpenAsync(SharePointConnectionChecks.Settings(connection, secrets, settings.Site), ct);
        var list = await session.FindListAsync(settings.Site, settings.List, ct);
        var items = await session.ListItemsAsync(list, settings.Conditions, MaxItems, ct);

        var known = (await db.SharePointItems.AsNoTracking()
                .Where(i => i.WorkflowId == step.WorkflowId && i.NodeId == step.NodeId)
                .Select(i => i.ItemKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var waiting = items.Select(i => (Item: i, Key: SharePointFolderPolling.Hash("list", list.ListId, i.Id)))
            .Where(i => known.Add(i.Key)) // also an item listed twice
            .OrderBy(i => i.Item.Created).ThenBy(i => i.Item.Id, StringComparer.Ordinal)
            .ToList();
        if (await FollowListAsync(step, waiting.Select(w => w.Key), ct))
        {
            return null;
        }

        var columns = SharePointListRules.ParseColumns(settings.Columns).Columns;
        string? unread = null;
        foreach (var (item, key) in waiting)
        {
            ct.ThrowIfCancellationRequested();
            if (tally.Started + tally.Rejected >= MaxRunsPerPoll || clock.GetUtcNow() >= stopAt)
            {
                break; // the rest wait for the next check
            }

            try
            {
                if (await session.ReadItemAsync(list, item.Id, columns, ct) is { } fields)
                {
                    await StartRunAsync(step, item, key, fields, tally, ct);
                }
            }
            catch (SharePointException ex) when (ex.Code == "sharepoint.access_denied")
            {
                unread ??= ex.Code; // this item only: the others are still read
            }
        }

        return unread;
    }

    /// <summary>
    /// The first successful look at a list (or at a changed filter): unless the step runs existing items too, every matching item is remembered and never
    /// starts a run. True when that was done, so there is nothing left to start.
    /// </summary>
    private async Task<bool> FollowListAsync(InputStep<SharePointListSettings> step, IEnumerable<string> keys, CancellationToken ct)
    {
        var watch = await db.SharePointWatches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, ct);
        if (watch.SourceKey == step.Settings.SourceKey)
        {
            db.ChangeTracker.Clear();
            return false;
        }

        if (!step.Settings.RunExisting)
        {
            db.SharePointItems.AddRange(keys.Select(k => Item(step, k, SharePointItemState.Existing)));
        }

        watch.Follow(step.Settings.SourceKey);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return !step.Settings.RunExisting;
    }

    /// <summary>Submits the run; what Verso remembers about the item is saved with it, so an item can't start two runs and none is lost.</summary>
    private async Task StartRunAsync(InputStep<SharePointListSettings> step, SharePointListEntry item, string key, JsonObject fields, Tally tally, CancellationToken ct)
    {
        var data = new JsonObject
        {
            [DataKey] = new JsonObject { ["id"] = item.Id, ["createdAt"] = SharePointFileFetch.Time(item.Created), ["fields"] = fields },
        };
        db.SharePointItems.Add(Item(step, key, SharePointItemState.Started));
        var runKey = SharePointFolderPolling.Hash(step.NodeId, key)[..32]; // the step's own, so two steps on one list each run an item once (ADR 0095)
        Result<Submission> submitted;
        try
        {
            using var payload = JsonDocument.Parse(data.ToJsonString());
            submitted = await new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>()).SubmitAsync(
                step.WorkflowKey, RunKeyPrefix + runKey, runKey, new SubmitExecutionRequest(payload.RootElement), ct, startType: NodeCatalog.SharePointList, startNode: step.NodeId);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // another Worker took the same item first; nothing of this one was saved
            return;
        }

        db.ChangeTracker.Clear();
        if (submitted.IsSuccess)
        {
            tally.Started += submitted.Value!.Created ? 1 : 0;
            return;
        }

        switch (submitted.Error!.Code)
        {
            case "execution.idempotency_conflict":
                return; // another Worker's run, with the item's values a moment earlier
            case "validation":
                break; // too much data for a run: refused below, and not tried again
            case "workflow.inactive" or "workflow.not_published" or "workflow.not_found":
                throw new SharePointException("sharepoint.workflow_unavailable");
            default:
                throw new SharePointException("sharepoint.run_not_started");
        }

        db.SharePointItems.Add(Item(step, key, SharePointItemState.Refused));
        Audit(Actions.ItemRejected, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection = step.Settings.Connection, reason = "item.data_refused" });
        try
        {
            await db.SaveChangesAsync(ct);
            tally.Rejected++;
        }
        catch (DbUpdateException)
        {
            // another Worker dealt with the same item
        }

        db.ChangeTracker.Clear();
    }

    /// <summary>An item runs once whatever changes later, so its version is only a fixed mark.</summary>
    private SharePointItem Item(InputStep<SharePointListSettings> step, string key, SharePointItemState state) =>
        SharePointItem.Record(step.WorkflowId, step.NodeId, key, key, state, clock.GetUtcNow());

    private void Audit(string action, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, "Workflow", id.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "SharePoint list check for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "SharePoint list check for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SharePoint list input of workflow {WorkflowKey} has a schedule this Worker can't evaluate (cron or time zone); it is not checked")]
    private static partial void LogScheduleInvalid(ILogger logger, string workflowKey);
}
