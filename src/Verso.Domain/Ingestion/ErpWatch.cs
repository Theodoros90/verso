namespace Verso.Domain.Ingestion;

/// <summary>
/// The poll state of one ERP connector with an API connection (ADR 0096). A Worker takes a poll by a
/// conditional update of <see cref="LockedUntil"/> (one Worker polls a step at a time). <see cref="Schedule"/> is the step's cron and time
/// zone as last seen, so a new published schedule recomputes <see cref="NextDueAt"/>. <see cref="FailingSince"/> is set while polls fail, so
/// <c>ErpPollFailed</c> is audited once per outage. Never holds a path, a filter, a record value or a secret.
/// </summary>
public sealed class ErpWatch
{
    public const int MaxScheduleLength = 200;

    private ErpWatch() { } // EF Core

    public Guid WorkflowId { get; private set; }
    /// <summary>The input step this state belongs to: a workflow may have several of one kind (ADR 0095).</summary>
    public string NodeId { get; private set; } = "";
    public string WorkflowKey { get; private set; } = "";
    public string ConnectionKey { get; private set; } = "";
    /// <summary><c>&lt;cron&gt; | &lt;time zone&gt;</c>.</summary>
    public string Schedule { get; private set; } = "";
    public DateTimeOffset? NextDueAt { get; private set; }
    public DateTimeOffset? LastPollAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    /// <summary>Null after a successful poll; the code of the last failure otherwise (for example <c>api.unreachable</c>).</summary>
    public string? LastCode { get; private set; }
    public DateTimeOffset? FailingSince { get; private set; }
    public int LastStarted { get; private set; }
    /// <summary>The last successful poll left records for later: the system had more than one answer holds, or more new ones than the step starts at once.</summary>
    public bool LastTruncated { get; private set; }

    public static ErpWatch Start(Guid workflowId, string nodeId, string workflowKey, string connectionKey, string schedule, DateTimeOffset? nextDueAt) =>
        new() { WorkflowId = workflowId, NodeId = nodeId, WorkflowKey = workflowKey, ConnectionKey = connectionKey, Schedule = Cut(schedule, MaxScheduleLength), NextDueAt = nextDueAt };

    /// <summary>A new published schedule (or connection): the next poll is recomputed from it.</summary>
    public void Reschedule(string workflowKey, string connectionKey, string schedule, DateTimeOffset? nextDueAt)
    {
        WorkflowKey = workflowKey;
        ConnectionKey = connectionKey;
        Schedule = Cut(schedule, MaxScheduleLength);
        NextDueAt = nextDueAt;
    }

    /// <summary>Records a successful poll. Returns true when this ends an outage.</summary>
    public bool Succeed(int started, bool truncated, DateTimeOffset now, DateTimeOffset? nextDueAt)
    {
        var recovered = FailingSince is not null;
        LastPollAt = now;
        LockedUntil = null;
        LastCode = null;
        FailingSince = null;
        LastStarted = started;
        LastTruncated = truncated;
        NextDueAt = nextDueAt;
        return recovered;
    }

    /// <summary>Records a failed poll. Returns true when this starts an outage (the first failure after a success).</summary>
    public bool Fail(string code, DateTimeOffset now, DateTimeOffset? nextDueAt)
    {
        var first = FailingSince is null;
        LastPollAt = now;
        LockedUntil = null;
        LastCode = Cut(code, 64);
        FailingSince ??= now;
        LastStarted = 0;
        NextDueAt = nextDueAt;
        return first;
    }

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;
}
