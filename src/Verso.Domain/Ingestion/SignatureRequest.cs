namespace Verso.Domain.Ingestion;

/// <summary>
/// A run waiting at a real Request e-signature step (ADR 0042): which run, step and loop item, the connection and the DocuSign envelope id, when the
/// envelope is due (its expiry plus a day) and when the Worker may next ask DocuSign for its status. No signer, subject or message: those went to DocuSign only.
/// Resolved when the envelope is completed, declined, voided or past due; resolved rows are removed later.
/// </summary>
public sealed class SignatureRequest
{
    public const int MaxNodeIdLength = 64;
    public const int MaxEnvelopeIdLength = 64;
    public const int MaxCodeLength = 64;

    private SignatureRequest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }
    public Guid ExecutionId { get; private set; }
    public string NodeId { get; private set; } = "";
    public int Iteration { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public string EnvelopeId { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset DueAt { get; private set; }
    public DateTimeOffset NextCheckAt { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    /// <summary>The code of the last check that failed, or null when the last check worked.</summary>
    public string? LastError { get; private set; }
    /// <summary>When checks started failing in a row (null when the last one worked).</summary>
    public DateTimeOffset? FailingSince { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }

    public static SignatureRequest Create(
        Guid workflowId, Guid executionId, string nodeId, int iteration, string connectionKey, string envelopeId, DateTimeOffset now, DateTimeOffset dueAt, DateTimeOffset firstCheckAt) => new()
    {
        Id = Guid.CreateVersion7(now),
        WorkflowId = workflowId,
        ExecutionId = executionId,
        NodeId = nodeId,
        Iteration = iteration,
        ConnectionKey = connectionKey,
        EnvelopeId = envelopeId,
        CreatedAt = now,
        DueAt = dueAt,
        NextCheckAt = firstCheckAt,
    };

    /// <summary>A check worked and the envelope is still out: ask again at <paramref name="next"/>.</summary>
    public void Checked(DateTimeOffset now, DateTimeOffset next)
    {
        LastCheckedAt = now;
        LastError = null;
        FailingSince = null;
        NextCheckAt = next;
    }

    /// <summary>A check failed: try again at <paramref name="next"/>.</summary>
    public void CheckFailed(string code, DateTimeOffset now, DateTimeOffset next)
    {
        LastCheckedAt = now;
        LastError = code.Length > MaxCodeLength ? code[..MaxCodeLength] : code;
        FailingSince ??= now;
        NextCheckAt = next;
    }

    public void Resolve(DateTimeOffset now) => ResolvedAt ??= now;
}
