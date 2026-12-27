using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Executions;
using Verso.Domain;
using Verso.Domain.Audit;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;

namespace Verso.Application.Printing;

/// <summary>
/// The Worker's follow-up of the print jobs runs wait for (ADR 0084, point 4). Each open job is asked for once a minute. Completed: the run continues down
/// <c>success</c>. Cancelled, aborted, forgotten by the printer or not finished in time: <c>failed</c>, with the code in the step's result. A printer that can't
/// be reached is asked again until the time limit. Two resolutions of one run at once are settled by the execution's concurrency check.
/// </summary>
public sealed partial class PrintJobPolling(IVersoDbContext db, PrintDocumentService printing, IExecutionJobs jobs, TimeProvider clock, ILogger<PrintJobPolling> logger)
{
    public const string ActorId = "verso.print-polling";
    public const string ActorName = "Verso Worker (printing)";
    public const int Batch = 50;

    /// <summary>How often one job is asked for.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>The first look comes sooner: most jobs are short, and some printers forget a finished job within minutes.</summary>
    public static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(7);

    /// <summary>One pass: checks the due jobs. Returns how many runs it resumed.</summary>
    public async Task<int> PollAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = await db.PrintJobWaits.AsNoTracking().Where(w => w.ResolvedAt == null && w.NextCheckAt <= now)
            .OrderBy(w => w.NextCheckAt).Take(Batch).Select(w => w.Id).ToListAsync(ct);
        var resumed = 0;
        foreach (var id in due)
        {
            try
            {
                if (await CheckAsync(id, ct) is { } executionId)
                {
                    Dispatch(executionId);
                    resumed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                LogCheckFailed(logger, id, ex); // the wait stays open; the next pass tries again
            }
        }

        return resumed;
    }

    /// <summary>Removes waits resolved more than <see cref="ResolvedRetention"/> ago.</summary>
    public Task<int> CleanUpAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - ResolvedRetention;
        return db.PrintJobWaits.Where(w => w.ResolvedAt != null && w.ResolvedAt < before).ExecuteDeleteAsync(ct);
    }

    private async Task<Guid?> CheckAsync(Guid waitId, CancellationToken ct)
    {
        var wait = await db.PrintJobWaits.SingleOrDefaultAsync(w => w.Id == waitId, ct);
        if (wait is null || wait.ResolvedAt is not null)
        {
            return null;
        }

        var status = await printing.JobStatusAsync(wait.ConnectionKey, wait.PrinterJobId, ct);
        var now = clock.GetUtcNow();
        var execution = await db.Executions.Include(e => e.Steps).SingleOrDefaultAsync(e => e.Id == wait.ExecutionId, ct);
        var step = execution?.Steps.SingleOrDefault(s => s.NodeId == wait.NodeId && s.Iteration == wait.Iteration);
        if (execution is not { Status: ExecutionStatus.AwaitingApproval } || step is not { Status: StepStatus.Waiting })
        {
            wait.Resolve(now); // the run no longer waits: only the wait is closed
            await db.SaveChangesAsync(ct);
            return null;
        }

        var (code, state) = status switch
        {
            { Code: null, State: PrinterJobState.Completed } => (null, "completed"),
            { Code: null, State: PrinterJobState.Cancelled } => ("print.job_cancelled", "cancelled"),
            { Code: null, State: PrinterJobState.Aborted } => ("print.job_aborted", "aborted"),
            { Code: null, State: PrinterJobState.Gone } => ("print.result_unknown", "unknown"),
            _ when now >= wait.DueAt => ("print.not_finished", "unfinished"),
            _ => ((string?)null, (string?)null),
        };
        if (state is not null)
        {
            return await ResolveAsync(wait, execution, code, state, status.Code, now, ct);
        }

        if (status.Code is not null)
        {
            LogUnreadable(logger, wait.Id, status.Code);
        }
        else
        {
            ShowAttention(execution, step, wait, status.State == PrinterJobState.NeedsAttention, now);
        }

        var next = now + PollInterval;
        wait.Checked(status.Code, now, next > wait.DueAt ? wait.DueAt : next);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Tells the run page when the printer starts or stops needing a person (out of paper, a jam). Written only when it changes.</summary>
    private void ShowAttention(Execution execution, ExecutionStep step, PrintJobWait wait, bool attention, DateTimeOffset now)
    {
        var result = JsonNode.Parse(step.Result ?? "{}") as JsonObject ?? [];
        if ((result["needsAttention"]?.GetValue<bool>() ?? false) == attention)
        {
            return;
        }

        result["needsAttention"] = attention;
        step.UpdateWaiting(result.ToJsonString());
        db.ExecutionEvents.Add(ExecutionEvent.Record(execution.Id, ExecutionEventTypes.PrintStateChanged, now, wait.NodeId, EventData(wait, new { needsAttention = attention })));
    }

    private async Task<Guid?> ResolveAsync(PrintJobWait wait, Execution execution, string? code, string state, string? lastError, DateTimeOffset now, CancellationToken ct)
    {
        var step = execution.Step(wait.NodeId, wait.Iteration);
        var result = JsonNode.Parse(step.Result ?? "{}") as JsonObject ?? [];
        result.Remove("needsAttention");
        result["state"] = state;
        result["endedAt"] = now;
        if (code is not null)
        {
            result["code"] = code;
            result["message"] = PrintMessages.For(code);
        }

        if (lastError is not null)
        {
            result["lastError"] = lastError;
        }

        var port = code is null ? PrintDocumentStep.Success : PrintDocumentStep.Failed;
        wait.Resolve(now);
        try
        {
            execution.Decide(wait.NodeId, wait.Iteration, port, result.ToJsonString(), now);
            db.ExecutionEvents.Add(ExecutionEvent.Record(execution.Id, ExecutionEventTypes.PrintResolved, now, wait.NodeId, EventData(wait, new { output = port, status = state })));
            db.AuditEntries.Add(AuditEntry.Record(
                ExecutionService.Actions.PrintJobEnded, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
                JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = wait.NodeId, iteration = wait.Iteration, connection = wait.ConnectionKey, printerJobId = wait.PrinterJobId, state, code }),
                execution.CorrelationId));
            await db.SaveChangesAsync(ct);
            return execution.Id;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); // the engine or an operator changed the run first: the next pass looks again
            return null;
        }
        catch (DomainRuleException)
        {
            db.ChangeTracker.Clear();
            return null;
        }
    }

    private static string EventData(PrintJobWait wait, object data)
    {
        var json = JsonSerializer.SerializeToNode(data)!.AsObject();
        if (wait.Iteration > 0)
        {
            json["iteration"] = wait.Iteration;
        }

        return json.ToJsonString();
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Checking print job {WaitId} failed; it stays open and is checked again")]
    private static partial void LogCheckFailed(ILogger logger, Guid waitId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Print job {WaitId}: the printer could not be asked ({Code}); checked again later")]
    private static partial void LogUnreadable(ILogger logger, Guid waitId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queueing execution {ExecutionId} after its print job ended failed; the dispatcher will queue it")]
    private static partial void LogEnqueueFailed(ILogger logger, Guid executionId, Exception exception);
}
