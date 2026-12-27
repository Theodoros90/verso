namespace Verso.Domain.Ingestion;

/// <summary>
/// A run waiting at a Print document step until its printer says the job ended (ADR 0084): which run, step and loop item, the connection, the printer's job
/// number, until when the run waits and when the Worker asks next. No document or file name. Resolved rows are removed later.
/// </summary>
public sealed class PrintJobWait
{
    public const int MaxNodeIdLength = 64;
    public const int MaxCodeLength = 64;

    private PrintJobWait() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ExecutionId { get; private set; }
    public string NodeId { get; private set; } = "";
    public int Iteration { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public int PrinterJobId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset DueAt { get; private set; }
    public DateTimeOffset NextCheckAt { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    /// <summary>The code of the last check that failed, or null when the last check worked.</summary>
    public string? LastError { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }

    public static PrintJobWait Create(
        Guid executionId, string nodeId, int iteration, string connectionKey, int printerJobId, DateTimeOffset now, DateTimeOffset dueAt, DateTimeOffset firstCheckAt) => new()
    {
        Id = Guid.CreateVersion7(now),
        ExecutionId = executionId,
        NodeId = nodeId,
        Iteration = iteration,
        ConnectionKey = connectionKey,
        PrinterJobId = printerJobId,
        CreatedAt = now,
        DueAt = dueAt,
        NextCheckAt = firstCheckAt,
    };

    /// <summary>The job is still open, or (with <paramref name="error"/>) the printer couldn't be asked: look again at <paramref name="next"/>.</summary>
    public void Checked(string? error, DateTimeOffset now, DateTimeOffset next)
    {
        LastCheckedAt = now;
        LastError = error is { Length: > MaxCodeLength } ? error[..MaxCodeLength] : error;
        NextCheckAt = next;
    }

    public void Resolve(DateTimeOffset now) => ResolvedAt ??= now;
}
