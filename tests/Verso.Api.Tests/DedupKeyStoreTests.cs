using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Executions;
using Verso.Domain.Executions;
using Verso.Infrastructure.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Deduplicate step's key store (ADR 0033): one claim per key, a run's own claim is still its own, expired rows count as free, release and
/// clean-up. Each test uses its own workflow id and synthetic fingerprints, so tests never see each other's rows.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class DedupKeyStoreTests(MigratedDatabaseFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private const string Path = "invoice.number";

    private async Task<T> WithStore<T>(Func<DedupKeyStore, VersoDbContext, Task<T>> action)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        return await action(new DedupKeyStore(db), db);
    }

    private static string Fingerprint() => DeduplicateStep.Hash("s:" + Guid.NewGuid());

    private static DedupClaim Claim(Guid workflow, string hash, Guid execution, string node = "dedup", int iteration = 0, Guid? batch = null,
        DateTimeOffset? now = null, DateTimeOffset? expires = null) =>
        new(workflow, Path, hash, batch, execution, node, iteration, now ?? Now, expires ?? (now ?? Now).AddDays(30));

    private Task<bool> ClaimAsync(DedupClaim claim) => WithStore((store, _) => store.ClaimAsync(claim, CancellationToken.None));

    private Task<int> RowsAsync(Guid workflow) => WithStore((_, db) => db.DedupKeys.CountAsync(k => k.WorkflowId == workflow));

    /// <summary>A run row in the given state (no steps), so clean-up can see whether it finished.</summary>
    private Task<Guid> ExecutionAsync(Guid workflow, ExecutionStatus status) => WithStore(async (_, db) =>
    {
        var execution = Execution.Submit(workflow, "dedup-store", Guid.NewGuid(), 1, "{}", Guid.NewGuid().ToString("N"), "corr", "{}",
            new string('0', 64), [], "synthetic.operator", Now);
        switch (status)
        {
            case ExecutionStatus.Succeeded: execution.Succeed(Now); break;
            case ExecutionStatus.Rejected: execution.Reject("data.invalid", "Synthetic.", Now); break;
            case ExecutionStatus.Failed: execution.Fail("render.failed", "Synthetic.", Now); break;
        }

        db.Executions.Add(execution);
        await db.SaveChangesAsync();
        if (status == ExecutionStatus.AwaitingApproval)
        {
            await db.Executions.Where(e => e.Id == execution.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, ExecutionStatus.AwaitingApproval));
        }

        return execution.Id;
    });

    [Fact]
    public async Task FirstClaimIsUnique_AnotherRunWithTheSameKeyIsADuplicate()
    {
        var workflow = Guid.NewGuid();
        var hash = Fingerprint();

        Assert.True(await ClaimAsync(Claim(workflow, hash, Guid.NewGuid())));
        Assert.False(await ClaimAsync(Claim(workflow, hash, Guid.NewGuid())));
        Assert.True(await ClaimAsync(Claim(workflow, Fingerprint(), Guid.NewGuid())));
        Assert.Equal(2, await RowsAsync(workflow));
    }

    [Fact]
    public async Task TheSameRunStepAndItemClaimingAgainIsStillUnique_AnotherItemIsNot()
    {
        var workflow = Guid.NewGuid();
        var hash = Fingerprint();
        var run = Guid.NewGuid();

        Assert.True(await ClaimAsync(Claim(workflow, hash, run)));
        Assert.True(await ClaimAsync(Claim(workflow, hash, run)));
        Assert.False(await ClaimAsync(Claim(workflow, hash, run, iteration: 1)));
        Assert.False(await ClaimAsync(Claim(workflow, hash, run, node: "dedup2")));
        Assert.Equal(1, await RowsAsync(workflow));
    }

    [Fact]
    public async Task AKeyIsPerWorkflowAndKeyPath()
    {
        var hash = Fingerprint();

        Assert.True(await ClaimAsync(Claim(Guid.NewGuid(), hash, Guid.NewGuid())));
        Assert.True(await ClaimAsync(Claim(Guid.NewGuid(), hash, Guid.NewGuid())));
        var workflow = Guid.NewGuid();
        Assert.True(await ClaimAsync(Claim(workflow, hash, Guid.NewGuid())));
        Assert.True(await ClaimAsync(Claim(workflow, hash, Guid.NewGuid()) with { KeyPath = "invoice.reference" }));
    }

    [Fact]
    public async Task BatchClaimsOfOneRunDoNotBlockAnotherRun_NorAcrossRunClaims()
    {
        var workflow = Guid.NewGuid();
        var hash = Fingerprint();
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();

        Assert.True(await ClaimAsync(Claim(workflow, hash, runA, batch: runA)));
        Assert.False(await ClaimAsync(Claim(workflow, hash, runA, iteration: 1, batch: runA)));
        Assert.True(await ClaimAsync(Claim(workflow, hash, runB, batch: runB)));
        Assert.True(await ClaimAsync(Claim(workflow, hash, Guid.NewGuid())));
    }

    [Fact]
    public async Task AnExpiredRowCountsAsFree_AndIsReplaced()
    {
        var workflow = Guid.NewGuid();
        var hash = Fingerprint();
        var old = Guid.NewGuid();

        Assert.True(await ClaimAsync(Claim(workflow, hash, old, now: Now.AddDays(-31), expires: Now.AddDays(-1))));
        var next = Guid.NewGuid();
        Assert.True(await ClaimAsync(Claim(workflow, hash, next)));

        var owner = await WithStore((_, db) => db.DedupKeys.Where(k => k.WorkflowId == workflow).Select(k => k.ExecutionId).SingleAsync());
        Assert.Equal(next, owner);
    }

    // Review finding 1: a run that waits (an approval for days) must keep its key past the expiry, or a repeat passes as unique and the original fails on resume.
    [Theory]
    [InlineData(ExecutionStatus.Queued, false)]
    [InlineData(ExecutionStatus.AwaitingApproval, false)]
    [InlineData(ExecutionStatus.Succeeded, true)]
    public async Task AnExpiredRowOfARunStillGoingIsKept_OnlyAFinishedRunsRowIsFree(ExecutionStatus status, bool free)
    {
        var workflow = Guid.NewGuid();
        var hash = Fingerprint();
        var run = await ExecutionAsync(workflow, status);
        Assert.True(await ClaimAsync(Claim(workflow, hash, run, batch: null, now: Now.AddDays(-3), expires: Now.AddDays(-1))));

        Assert.Equal(free, await ClaimAsync(Claim(workflow, hash, Guid.NewGuid())));
        await WithStore((store, _) => store.CleanupAsync(Now, CancellationToken.None));
        Assert.Equal(1, await RowsAsync(workflow)); // still the waiting run's, or the new claim's
    }

    [Fact]
    public async Task TwoRunsClaimingTheSameKeyAtOnce_ExactlyOneIsUnique()
    {
        for (var round = 0; round < 5; round++)
        {
            var workflow = Guid.NewGuid();
            var hash = Fingerprint();
            var claims = Enumerable.Range(0, 4).Select(_ => ClaimAsync(Claim(workflow, hash, Guid.NewGuid()))).ToArray();

            var results = await Task.WhenAll(claims);

            Assert.Single(results, r => r);
            Assert.Equal(1, await RowsAsync(workflow));
        }
    }

    [Fact]
    public async Task ReleaseFreesAllTheRunsKeys_OrOnlyItsBatchKeys()
    {
        var workflow = Guid.NewGuid();
        var across = Fingerprint();
        var batch = Fingerprint();
        var run = Guid.NewGuid();
        await ClaimAsync(Claim(workflow, across, run));
        await ClaimAsync(Claim(workflow, batch, run, batch: run));

        await WithStore(async (store, _) => { await store.ReleaseAsync(run, batchOnly: true, CancellationToken.None); return 0; });
        Assert.Equal(1, await RowsAsync(workflow));
        Assert.False(await ClaimAsync(Claim(workflow, across, Guid.NewGuid())));

        await WithStore(async (store, _) => { await store.ReleaseAsync(run, batchOnly: false, CancellationToken.None); return 0; });
        Assert.Equal(0, await RowsAsync(workflow));
        Assert.True(await ClaimAsync(Claim(workflow, across, Guid.NewGuid())));
    }

    [Fact]
    public async Task CleanupRemovesExpiredRows_RowsOfRejectedOrFailedRuns_AndBatchRowsOfFinishedRuns()
    {
        var workflow = Guid.NewGuid();
        var succeeded = await ExecutionAsync(workflow, ExecutionStatus.Succeeded);
        var rejected = await ExecutionAsync(workflow, ExecutionStatus.Rejected);
        var failed = await ExecutionAsync(workflow, ExecutionStatus.Failed);
        var running = await ExecutionAsync(workflow, ExecutionStatus.Queued);

        var kept = Fingerprint();
        await ClaimAsync(Claim(workflow, kept, succeeded));                                       // kept: a Succeeded run's across-runs key
        await ClaimAsync(Claim(workflow, Fingerprint(), succeeded, batch: succeeded));            // removed: batch key of a finished run
        await ClaimAsync(Claim(workflow, Fingerprint(), rejected));                               // removed
        await ClaimAsync(Claim(workflow, Fingerprint(), failed));                                 // removed
        var waiting = Fingerprint();
        await ClaimAsync(Claim(workflow, waiting, running, batch: running));                      // kept: the run is still going
        await ClaimAsync(Claim(workflow, Fingerprint(), succeeded, node: "old", now: Now.AddDays(-8), expires: Now.AddDays(-1))); // removed: expired

        var removed = await WithStore((store, _) => store.CleanupAsync(Now, CancellationToken.None));

        Assert.True(removed >= 4);
        var left = await WithStore((_, db) => db.DedupKeys.Where(k => k.WorkflowId == workflow).Select(k => k.KeyHash).ToListAsync());
        Assert.Equal(new[] { kept, waiting }.Order(StringComparer.Ordinal), left.Order(StringComparer.Ordinal));
    }
}
