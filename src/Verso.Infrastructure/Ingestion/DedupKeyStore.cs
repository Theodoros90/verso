using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Domain.Executions;
using Verso.Infrastructure.Persistence;

namespace Verso.Infrastructure.Ingestion;

/// <summary>
/// The Deduplicate step's key store (ADR 0033) in <c>ingestion.DedupKeys</c>. A claim is one conditional INSERT (key-range locked, so two claims of
/// the same key at the same moment can't both insert; the unique index is the last word), written as SQL so the engine's tracked changes are never
/// touched or saved by it. An expired row is removed first, so it counts as free, but only once its run is over: a run still going (waiting days for
/// an approval, say) keeps its key past the expiry. Only fingerprints are stored, never a value.
/// </summary>
internal sealed class DedupKeyStore(VersoDbContext db) : IDedupKeys
{
    private const string SameKey =
        "WorkflowId = @workflow AND KeyPath = @path AND KeyHash = @hash AND " +
        "(BatchExecutionId = @batch OR (BatchExecutionId IS NULL AND @batch IS NULL))";

    /// <summary>The row's run is not over (a run with no row at all counts as over).</summary>
    private const string RunGoing =
        "EXISTS (SELECT 1 FROM [executions].[Executions] e WHERE e.Id = [ingestion].[DedupKeys].ExecutionId " +
        "AND e.Status NOT IN ('Succeeded', 'Rejected', 'Failed'))";

    private const string ClaimSql =
        "DELETE FROM [ingestion].[DedupKeys] WHERE " + SameKey + " AND ExpiresAt <= @now AND NOT " + RunGoing + ";\n" +
        "INSERT INTO [ingestion].[DedupKeys] (Id, WorkflowId, KeyPath, KeyHash, BatchExecutionId, ExecutionId, NodeId, Iteration, ClaimedAt, ExpiresAt)\n" +
        "SELECT @id, @workflow, @path, @hash, @batch, @execution, @node, @iteration, @now, @expires\n" +
        "WHERE NOT EXISTS (SELECT 1 FROM [ingestion].[DedupKeys] WITH (UPDLOCK, HOLDLOCK) WHERE " + SameKey + ");";

    public async Task<bool> ClaimAsync(DedupClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        try
        {
            await db.Database.ExecuteSqlRawAsync(ClaimSql, Parameters(claim), ct);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627) { } // another claim inserted the same key first: who holds it is read below

        // Unique when the key's row is this run's, for this step and item: inserted now, or claimed before (a retried or resumed run).
        var holder = await db.DedupKeys.AsNoTracking()
            .Where(k => k.WorkflowId == claim.WorkflowId && k.KeyPath == claim.KeyPath && k.KeyHash == claim.KeyHash
                && k.BatchExecutionId == claim.BatchExecutionId)
            .Select(k => new { k.ExecutionId, k.NodeId, k.Iteration })
            .SingleOrDefaultAsync(ct);
        return holder is not null && holder.ExecutionId == claim.ExecutionId && holder.NodeId == claim.NodeId && holder.Iteration == claim.Iteration;
    }

    public Task ReleaseAsync(Guid executionId, bool batchOnly, CancellationToken ct) =>
        db.DedupKeys.Where(k => k.ExecutionId == executionId && (!batchOnly || k.BatchExecutionId != null)).ExecuteDeleteAsync(ct);

    public Task<int> CleanupAsync(DateTimeOffset now, CancellationToken ct) =>
        db.DedupKeys.Where(k => (k.ExpiresAt <= now && !db.Executions.Any(e => e.Id == k.ExecutionId
                    && e.Status != ExecutionStatus.Succeeded && e.Status != ExecutionStatus.Rejected && e.Status != ExecutionStatus.Failed))
            || db.Executions.Any(e => e.Id == k.ExecutionId
                && (e.Status == ExecutionStatus.Rejected || e.Status == ExecutionStatus.Failed
                    || (k.BatchExecutionId != null && e.Status == ExecutionStatus.Succeeded))))
            .ExecuteDeleteAsync(ct);

    private static SqlParameter[] Parameters(DedupClaim claim) =>
    [
        new("@id", SqlDbType.UniqueIdentifier) { Value = Guid.CreateVersion7(claim.Now) },
        new("@workflow", SqlDbType.UniqueIdentifier) { Value = claim.WorkflowId },
        new("@path", SqlDbType.NVarChar, Domain.Ingestion.DedupKey.MaxKeyPathLength) { Value = claim.KeyPath },
        new("@hash", SqlDbType.Char, 64) { Value = claim.KeyHash },
        new("@batch", SqlDbType.UniqueIdentifier) { Value = (object?)claim.BatchExecutionId ?? DBNull.Value },
        new("@execution", SqlDbType.UniqueIdentifier) { Value = claim.ExecutionId },
        new("@node", SqlDbType.NVarChar, Domain.Ingestion.DedupKey.MaxNodeIdLength) { Value = claim.NodeId },
        new("@iteration", SqlDbType.Int) { Value = claim.Iteration },
        new("@now", SqlDbType.DateTimeOffset) { Value = claim.Now },
        new("@expires", SqlDbType.DateTimeOffset) { Value = claim.ExpiresAt },
    ];
}
