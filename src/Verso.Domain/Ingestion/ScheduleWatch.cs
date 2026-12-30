namespace Verso.Domain.Ingestion;

/// <summary>
/// The schedule state of one enabled Scheduled trigger of a workflow (ADR 0026). A Worker takes a fire by a conditional update of
/// <see cref="LockedUntil"/> (one Worker fires a step at a time). <see cref="Schedule"/> is the step's cron and time zone as last seen, so a new
/// published schedule recomputes <see cref="NextDueAt"/>. <see cref="RetryOf"/> is the scheduled time whose run could not be started and is tried
/// again. <see cref="FailingSince"/> is set while fires fail, so <c>ScheduledRunFailed</c> is audited once per outage. Never holds data or a secret.
/// </summary>
public sealed class ScheduleWatch
{
    public const int MaxScheduleLength = 200;

    private ScheduleWatch() { } // EF Core

    public Guid WorkflowId { get; private set; }
    /// <summary>The input step this state belongs to: a workflow may have several of one kind (ADR 0095).</summary>
    public string NodeId { get; private set; } = "";
    public string WorkflowKey { get; private set; } = "";
    /// <summary><c>&lt;cron&gt; | &lt;time zone&gt;</c>.</summary>
    public string Schedule { get; private set; } = "";
    public DateTimeOffset? NextDueAt { get; private set; }
    /// <summary>The scheduled time whose run failed to start; the next try fires for this time (so the run key stays the same).</summary>
    public DateTimeOffset? RetryOf { get; private set; }
    public DateTimeOffset? LastFiredAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    public string? LastCode { get; private set; }
    public DateTimeOffset? FailingSince { get; private set; }

    public static ScheduleWatch Start(Guid workflowId, string nodeId, string workflowKey, string schedule, DateTimeOffset? nextDueAt) =>
        new() { WorkflowId = workflowId, NodeId = nodeId, WorkflowKey = workflowKey, Schedule = Cut(schedule, MaxScheduleLength), NextDueAt = nextDueAt };

    /// <summary>A new published schedule: the next fire is recomputed from it and a pending retry is dropped.</summary>
    public void Reschedule(string workflowKey, string schedule, DateTimeOffset? nextDueAt)
    {
        WorkflowKey = workflowKey;
        Schedule = Cut(schedule, MaxScheduleLength);
        NextDueAt = nextDueAt;
        RetryOf = null;
    }

    /// <summary>Records a fire whose run exists. Returns true when this ends an outage.</summary>
    public bool Succeed(DateTimeOffset now, DateTimeOffset? nextDueAt)
    {
        var recovered = FailingSince is not null;
        LastFiredAt = now;
        LockedUntil = null;
        LastCode = null;
        FailingSince = null;
        RetryOf = null;
        NextDueAt = nextDueAt;
        return recovered;
    }

    /// <summary>
    /// Records a fire that could not start its run: <paramref name="firedFor"/> is tried again at <paramref name="retryAt"/>, unless the next scheduled
    /// time comes first (then it is given up). Returns true when this starts an outage.
    /// </summary>
    public bool Fail(string code, DateTimeOffset firedFor, DateTimeOffset now, DateTimeOffset retryAt, DateTimeOffset? nextScheduled)
    {
        var first = FailingSince is null;
        LockedUntil = null;
        LastCode = Cut(code, 64);
        FailingSince ??= now;
        if (nextScheduled is { } next && next <= retryAt)
        {
            RetryOf = null;
            NextDueAt = next;
        }
        else
        {
            RetryOf = firedFor;
            NextDueAt = retryAt;
        }

        return first;
    }

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;
}
