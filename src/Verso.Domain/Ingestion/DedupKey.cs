namespace Verso.Domain.Ingestion;

/// <summary>
/// A business key a Deduplicate step has seen (ADR 0033): the SHA-256 fingerprint of the value at <see cref="KeyPath"/> in one workflow's runs,
/// never the value. <see cref="BatchExecutionId"/> is the run for the current-batch scope (the key only counts inside that run) and null across
/// runs. The row is written by one conditional INSERT (DedupKeyStore); this class is its mapping.
/// </summary>
public sealed class DedupKey
{
    public const int MaxKeyPathLength = 200;
    public const int MaxNodeIdLength = 64;

    private DedupKey() { } // EF Core

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }
    public string KeyPath { get; private set; } = "";
    public string KeyHash { get; private set; } = "";
    public Guid? BatchExecutionId { get; private set; }
    public Guid ExecutionId { get; private set; }
    public string NodeId { get; private set; } = "";
    public int Iteration { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
}
