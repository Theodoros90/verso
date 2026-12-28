using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;
using Verso.Domain.Audit;
using Verso.Domain.Executions;

namespace Verso.Application.Executions;

/// <summary>Limits of answering a submission with its document (ADR 0086), from the API's <c>Limits</c> section.</summary>
public sealed record ReturnDocumentOptions
{
    /// <summary>No configuration can make a request wait longer: proxies in front of the API give up after a while too.</summary>
    public const int WaitCeilingSeconds = 60;

    /// <summary>The longest wait; a longer one asked for is reduced to it. 0 turns waiting off.</summary>
    public int MaxWaitSeconds { get; init; } = 30;

    public int MaxWaitingRequests { get; init; } = 50;

    public int MaxWaitingRequestsPerUser { get; init; } = 10;

    /// <summary>How long after the run ended its submitter may collect the document.</summary>
    public int ReturnedDocumentHours { get; init; } = 24;

    /// <summary>The seconds to wait for a caller who asked for <paramref name="asked"/>; 0 = don't wait.</summary>
    public int WaitFor(int asked) => Math.Clamp(asked, 0, Math.Clamp(MaxWaitSeconds, 0, WaitCeilingSeconds));
}

/// <summary>The waiting requests of this API process (ADR 0086). Without a free place the caller gets the ordinary answer: the run was accepted already.</summary>
public sealed class WaitingPlaces(ReturnDocumentOptions options)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _byUser = new(StringComparer.Ordinal);
    private int _total;

    /// <summary>A place, given back when disposed; null when the process or this user has none left.</summary>
    public IDisposable? TryTake(string userId)
    {
        lock (_lock)
        {
            var own = _byUser.GetValueOrDefault(userId);
            if (_total >= options.MaxWaitingRequests || own >= options.MaxWaitingRequestsPerUser)
            {
                return null;
            }

            _total++;
            _byUser[userId] = own + 1;
            return new Place(this, userId);
        }
    }

    private void Release(string userId)
    {
        lock (_lock)
        {
            _total--;
            if (--_byUser[userId] == 0)
            {
                _byUser.Remove(userId);
            }
        }
    }

    private sealed class Place(WaitingPlaces places, string userId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                places.Release(userId);
            }
        }
    }
}

/// <summary>Where a run stands, as its waiting submitter needs to know.</summary>
public sealed record RunState(ExecutionStatus Status, string SubmittedBy, DateTimeOffset? CompletedAt, Guid? ReturnDocumentId, string? FailureCode, string? FailureMessage);

/// <summary>
/// The document a run returns to the system that submitted it (ADR 0086): waiting for the run to end, and handing over the file. Only the identity that
/// submitted the run gets it (to anyone else the run doesn't exist here), whether or not the document was archived; the bytes are checked against the
/// recorded SHA-256 and each delivery is audited before it is sent.
/// </summary>
public sealed class ReturnedDocumentService(IVersoDbContext db, IDocumentStore store, ICurrentUser user, TimeProvider clock, ReturnDocumentOptions options)
{
    /// <summary>One file offered to the submitter: <c>{ documentId, fileName, sha256, direct }</c>; direct = in the answer to the submission itself.</summary>
    public const string ReturnedAction = "DocumentReturned";

    private static readonly TimeSpan FirstReads = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LaterReads = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FirstReadsFor = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits until the run ends or starts waiting for a person or an event, at most <paramref name="wait"/>, and says where it stands. Short reads with nothing
    /// held in between. Null when the run isn't this user's: a replayed idempotency key can belong to someone else's run. <paramref name="stopping"/> (the API is
    /// shutting down) ends the wait early.
    /// </summary>
    public async Task<RunState?> WaitAsync(Guid executionId, TimeSpan wait, CancellationToken stopping, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stopping, ct);
        while (true)
        {
            var state = await StateAsync(executionId, ct);
            if (state is null || state.SubmittedBy != user.Id)
            {
                return null;
            }

            var left = wait - clock.GetElapsedTime(started);
            if (state.Status is not (ExecutionStatus.Queued or ExecutionStatus.Running) || left <= TimeSpan.Zero || stopping.IsCancellationRequested)
            {
                return state;
            }

            var pause = clock.GetElapsedTime(started) < FirstReadsFor ? FirstReads : LaterReads;
            try
            {
                await Task.Delay(pause < left ? pause : left, clock, either.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return state; // the API is stopping: the run goes on, the caller collects the document later
            }
        }
    }

    /// <summary>The run's returned document, for its submitter. <paramref name="direct"/>: it goes out as the answer to the submission itself.</summary>
    public async Task<Result<DocumentContent>> OpenAsync(Guid executionId, bool direct, CancellationToken ct)
    {
        var state = await StateAsync(executionId, ct);
        if (state is null || state.SubmittedBy != user.Id)
        {
            return AppError.NotFound("execution.not_found", $"Execution {executionId} was not found.");
        }

        switch (state.Status)
        {
            case ExecutionStatus.Rejected or ExecutionStatus.Failed:
                return AppError.Conflict("return.run_failed", $"The run ended {state.Status} ({state.FailureCode}), so it returns no document.");
            case not ExecutionStatus.Succeeded:
                return AppError.Conflict("return.not_ready", "The run hasn't finished yet. Try again later.");
        }

        if (state.ReturnDocumentId is not { } documentId)
        {
            return AppError.NotFound("return.no_document", "The run finished without passing a Return document step, so it returns no document.");
        }

        var now = clock.GetUtcNow();
        if (state.CompletedAt + TimeSpan.FromHours(options.ReturnedDocumentHours) < now)
        {
            return new AppError(ErrorKind.Gone, "return.expired", string.Create(CultureInfo.InvariantCulture, $"The document could be collected for {options.ReturnedDocumentHours} hours after the run ended."));
        }

        var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == documentId && d.ExecutionId == executionId, ct);
        var bytes = await store.ReadAsync(document.StorageKey, ct);
        if (bytes is null)
        {
            return AppError.Conflict("document.content_missing", "The file is missing from storage. Contact an administrator.");
        }

        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            return AppError.Conflict("document.integrity_failed", "The file doesn't match its recorded SHA-256, so it is not served. Contact an administrator.");
        }

        db.AuditEntries.Add(AuditEntry.Record(
            ReturnedAction, ExecutionService.EntityType, executionId.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { documentId, fileName = document.FileName, sha256 = document.Sha256, direct }),
            Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);
        return new DocumentContent(document.FileName, document.ContentType, bytes);
    }

    private Task<RunState?> StateAsync(Guid id, CancellationToken ct) => db.Executions.AsNoTracking().Where(e => e.Id == id)
        .Select(e => new RunState(e.Status, e.SubmittedBy, e.CompletedAt, e.ReturnDocumentId, e.FailureCode, e.FailureMessage))
        .SingleOrDefaultAsync(ct);
}
