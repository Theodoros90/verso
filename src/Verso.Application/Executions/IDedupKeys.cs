namespace Verso.Application.Executions;

/// <summary>
/// One key claim of a Deduplicate step (ADR 0033). <see cref="BatchExecutionId"/> is the run for the current batch scope and null across runs.
/// <see cref="KeyHash"/> is the SHA-256 hex of the value's canonical text, never the value.
/// </summary>
public sealed record DedupClaim(
    Guid WorkflowId, string KeyPath, string KeyHash, Guid? BatchExecutionId, Guid ExecutionId, string NodeId, int Iteration,
    DateTimeOffset Now, DateTimeOffset ExpiresAt);

/// <summary>The keys Deduplicate steps have seen (ADR 0033), in <c>ingestion.DedupKeys</c>. Never touches the caller's tracked changes.</summary>
public interface IDedupKeys
{
    /// <summary>
    /// True (Unique) when the key was free (or its row expired) and is now this step's, or is already this run's for the same step and item;
    /// false (Duplicate) when another run, step or item holds it. Two claims of the same key at the same moment: exactly one is true.
    /// </summary>
    Task<bool> ClaimAsync(DedupClaim claim, CancellationToken ct);

    /// <summary>Frees the run's keys: all of them, or only its current-batch keys when <paramref name="batchOnly"/>.</summary>
    Task ReleaseAsync(Guid executionId, bool batchOnly, CancellationToken ct);

    /// <summary>Removes expired keys, the keys of Rejected or Failed runs and the batch keys of finished runs. Returns the rows removed.</summary>
    Task<int> CleanupAsync(DateTimeOffset now, CancellationToken ct);
}
