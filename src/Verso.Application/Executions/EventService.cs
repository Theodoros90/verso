using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Workflows;
using Verso.Domain;
using Verso.Domain.Audit;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;

namespace Verso.Application.Executions;

/// <summary>An event for Wait for event steps (ADR 0036): its name, the key it is about, and optional data for the resumed runs.</summary>
public sealed record ReceiveEventRequest(string? Event, JsonElement? Key, JsonElement? Data);

/// <summary>How many waiting runs the event resumed (0 when none was waiting for it: events are never kept for later).</summary>
public sealed record EventReceivedDto(int Matched);

/// <summary>
/// Resolves the waits of real Wait for event steps (ADR 0036). An event resumes every run waiting for the same event name and key
/// (compared by fingerprint, the key itself is never stored) down the step's <c>received</c> output; the Worker resumes the waits past
/// their due time down <c>timeout</c>. Two resolutions of one wait at once are settled by the execution's concurrency check: the
/// first one wins, the other leaves the run alone. The audit records the event name and the number of runs, never the key or the data.
/// </summary>
public sealed partial class EventService(IVersoDbContext db, IExecutionJobs jobs, ICurrentUser user, TimeProvider clock, ILogger<EventService> logger)
{
    public const string EntityType = "Event";

    /// <summary>The most due waits one timeout pass resolves; the next pass takes the rest.</summary>
    public const int TimeoutBatch = 100;

    /// <summary>Audit entity ids hold 64 characters; a longer event name is cut there (the details keep it whole).</summary>
    private const int MaxEntityIdLength = 64;

    public static class Actions
    {
        public const string EventReceived = "EventReceived";
    }

    public async Task<Result<EventReceivedDto>> ReceiveAsync(ReceiveEventRequest? request, CancellationToken ct)
    {
        var eventName = request?.Event?.Trim();
        if (string.IsNullOrEmpty(eventName) || eventName.Length > EventWait.MaxEventLength || !EventName().IsMatch(eventName))
        {
            return Invalid("event", $"An event name of at most {EventWait.MaxEventLength} letters, digits, dots, dashes or underscores, starting with a letter.");
        }

        if (request!.Key is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } key)
        {
            return Invalid("key", "The key the event is about, such as a document number.");
        }

        if (WaitEventStep.IsTooLong(key))
        {
            return Invalid("key", $"At most {WaitEventStep.MaxKeyLength} characters.");
        }

        if (WaitEventStep.KeyHash(key) is not { } keyHash)
        {
            return Invalid("key", "A single value (text, number or true / false), not an object or a list.");
        }

        JsonNode? data = null;
        if (request.Data is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } given)
        {
            if (WaitEventStep.DataProblem(given) is { } problem)
            {
                return Invalid("data", problem);
            }

            data = JsonNode.Parse(given.GetRawText());
        }

        var waits = await db.EventWaits.AsNoTracking().Where(w => w.EventName == eventName && w.KeyHash == keyHash && w.ResolvedAt == null)
            .OrderBy(w => w.CreatedAt).Select(w => w.Id).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var resumed = 0;
        var failed = 0;
        ExceptionDispatchInfo? firstFailure = null;
        foreach (var waitId in waits)
        {
            var outcome = new JsonObject { ["receivedAt"] = now };
            if (data is not null)
            {
                outcome["data"] = data.DeepClone();
            }

            // Each wait is resolved and saved on its own. A failure on one leaves that wait open (the sender's retry resolves it) and does not
            // undo or hide the runs already resumed: they are queued at once and counted in the audit below.
            try
            {
                if (await ResolveAsync(waitId, WaitEventStep.Received, outcome, now, ct) is { } executionId)
                {
                    Dispatch(executionId);
                    resumed++;
                }
            }
#pragma warning disable CA1031 // reported after the audit: the request then fails, so the sender retries
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                db.ChangeTracker.Clear();
                LogResolveFailed(logger, waitId, ex);
                failed++;
                firstFailure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        db.AuditEntries.Add(AuditEntry.Record(
            Actions.EventReceived, EntityType, eventName.Length > MaxEntityIdLength ? eventName[..MaxEntityIdLength] : eventName, user.Id, user.Name, now,
            JsonSerializer.Serialize(failed == 0
                ? (object)new { @event = eventName, matched = resumed, hasData = data is not null }
                : new { @event = eventName, matched = resumed, failed, hasData = data is not null }), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);

        firstFailure?.Throw(); // some waits are still open: a server error, so the sender sends the event again
        return new EventReceivedDto(resumed);
    }

    /// <summary>Worker: resumes the waits past their due time down <c>timeout</c>. Returns how many runs it resumed.</summary>
    public async Task<int> TimeOutDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = await db.EventWaits.AsNoTracking().Where(w => w.ResolvedAt == null && w.DueAt <= now).OrderBy(w => w.DueAt).Take(TimeoutBatch)
            .Select(w => w.Id).ToListAsync(ct);
        var resumed = 0;
        foreach (var waitId in due)
        {
            if (await ResolveAsync(waitId, WaitEventStep.TimedOut, new JsonObject { ["timedOutAt"] = now }, now, ct) is { } executionId)
            {
                Dispatch(executionId);
                resumed++;
            }
        }

        return resumed;
    }

    /// <summary>Worker: removes waits resolved more than <see cref="WaitEventStep.ResolvedRetention"/> ago.</summary>
    public async Task<int> CleanUpAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - WaitEventStep.ResolvedRetention;
        return await db.EventWaits.Where(w => w.ResolvedAt != null && w.ResolvedAt < before).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Resolves one wait and saves. Returns its run's id when the run was waiting and now continues by <paramref name="port"/>; null when the wait
    /// was already resolved, its run no longer waited (the wait is only marked resolved), or another resolution got there first (nothing changed).
    /// </summary>
    private async Task<Guid?> ResolveAsync(Guid waitId, string port, JsonObject outcome, DateTimeOffset now, CancellationToken ct)
    {
        var wait = await db.EventWaits.SingleOrDefaultAsync(w => w.Id == waitId, ct);
        if (wait is null || wait.ResolvedAt is not null)
        {
            return null;
        }

        var execution = await db.Executions.Include(e => e.Steps).SingleOrDefaultAsync(e => e.Id == wait.ExecutionId, ct);
        var step = execution?.Steps.SingleOrDefault(s => s.NodeId == wait.NodeId && s.Iteration == wait.Iteration);
        var resumes = false;
        if (execution is { Status: ExecutionStatus.AwaitingApproval } && step is { Status: StepStatus.Waiting })
        {
            var result = JsonNode.Parse(step.Result ?? "{}") as JsonObject ?? [];
            foreach (var (name, value) in outcome)
            {
                result[name] = value?.DeepClone();
            }

            try
            {
                execution.Decide(wait.NodeId, wait.Iteration, port, result.ToJsonString(), now);
                db.ExecutionEvents.Add(ExecutionEvent.Record(execution.Id, ExecutionEventTypes.EventResolved, now, wait.NodeId,
                    JsonSerializer.Serialize(new { @event = wait.EventName, output = port, iteration = wait.Iteration > 0 ? wait.Iteration : (int?)null })));
                resumes = true;
            }
            catch (DomainRuleException)
            {
                // The step can no longer be decided: only the wait is closed.
            }
        }

        wait.Resolve(now);
        try
        {
            await db.SaveChangesAsync(ct);
            return resumes ? wait.ExecutionId : null;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another resolution (an event, the timeout) or the engine changed the run first: leave it to them.
            db.ChangeTracker.Clear();
            return null;
        }
    }

    private void Dispatch(Guid executionId)
    {
        try
        {
            jobs.Enqueue(executionId);
        }
#pragma warning disable CA1031 // any queueing failure is recovered by the dispatcher
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogEnqueueFailed(logger, executionId, ex);
        }
    }

    private static AppError Invalid(string field, string message) =>
        new(ErrorKind.Validation, "validation", message, new Dictionary<string, string[]> { [field] = [message] });

    [GeneratedRegex(NodeCatalog.EventNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex EventName();

    [LoggerMessage(Level = LogLevel.Error, Message = "Resolving event wait {WaitId} failed; it stays open until the event is sent again or it times out")]
    private static partial void LogResolveFailed(ILogger logger, Guid waitId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queueing execution {ExecutionId} after an event failed; the dispatcher will queue it")]
    private static partial void LogEnqueueFailed(ILogger logger, Guid executionId, Exception exception);
}
