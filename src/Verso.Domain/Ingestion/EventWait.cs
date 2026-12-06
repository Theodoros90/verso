namespace Verso.Domain.Ingestion;

/// <summary>
/// A run waiting at a Wait for event step (ADR 0036): which run, step and loop item, the event name it waits for, the SHA-256 fingerprint of its
/// correlation key (never the value) and when it times out. Resolved when the event arrives or the wait times out; resolved rows are removed later.
/// </summary>
public sealed class EventWait
{
    public const int MaxEventLength = 100;
    public const int MaxNodeIdLength = 64;

    private EventWait() { } // EF Core

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }
    public Guid ExecutionId { get; private set; }
    public string NodeId { get; private set; } = "";
    public int Iteration { get; private set; }
    public string EventName { get; private set; } = "";
    public string KeyHash { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset DueAt { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }

    public static EventWait Create(Guid workflowId, Guid executionId, string nodeId, int iteration, string eventName, string keyHash, DateTimeOffset now, DateTimeOffset dueAt) => new()
    {
        Id = Guid.CreateVersion7(now),
        WorkflowId = workflowId,
        ExecutionId = executionId,
        NodeId = nodeId,
        Iteration = iteration,
        EventName = eventName,
        KeyHash = keyHash,
        CreatedAt = now,
        DueAt = dueAt,
    };

    public void Resolve(DateTimeOffset now) => ResolvedAt ??= now;
}
