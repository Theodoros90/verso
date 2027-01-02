using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Application.Sftp;
using Verso.Application.Uploads;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.CloudFiles;

/// <summary>What is particular to one storage service: its step, the start of its codes, its key in the run data, its name in logs and its audit actions.</summary>
/// <param name="UnreadLast">
/// Whether a file that could not be read is remembered and tried after the files not tried yet, so many of them can't use up every place of a check (ADR 0099,
/// point 3).
/// </param>
public sealed record CloudInputKind(string NodeType, string Prefix, string DataKey, string Service, string FilesReceived, string FileRejected, string PollFailed, bool UnreadLast);

/// <summary>An opened folder: the account that is part of every file's identity, and the two ways to read.</summary>
public sealed record CloudFolder(
    string Account, Func<int, CancellationToken, Task<IReadOnlyList<CloudFile>>> ListAsync, Func<CloudFile, long, CancellationToken, Task<byte[]?>> ReadAsync, IAsyncDisposable? Session = null) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Session?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// The poll of an input that watches a folder in cloud storage (ADR 0098, point 3; ADR 0099, point 3), run by the Worker only: for every active workflow whose
/// latest published version has such a step, when its check is due and no other Worker holds it, checks the connection, lists the folder and starts one run per
/// new file. The files stay where they are; the service's table of items remembers them, each row saved together with its run. File names, contents and
/// secrets never go to logs or audit.
/// </summary>
public abstract class CloudFolderPolling<TSettings, TWatch, TItem>(
    IVersoDbContext db, CloudInputKind kind, CloudInputOptions options, ICurrentUser actor, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
    where TSettings : CloudFolderSettings
    where TWatch : CloudFolderWatch
    where TItem : CloudFileItem
{
    /// <summary>The longest pause taken from an answer, so a wrong one can't stop a step for good.</summary>
    private static readonly TimeSpan MaxPause = TimeSpan.FromHours(24);

    protected abstract DbSet<TWatch> Watches { get; }
    protected abstract DbSet<TItem> Items { get; }
    protected abstract TSettings Parse(JsonElement config);
    protected abstract TWatch NewWatch(Guid workflowId, string nodeId, string workflowKey, string connectionKey);
    protected abstract TItem NewItem(Guid workflowId, string nodeId, string itemKey, string version, CloudFileState state, DateTimeOffset now);

    /// <summary>Checks the connection and its switch, and opens the step's folder.</summary>
    protected abstract Task<CloudFolder> OpenAsync(TSettings settings, CancellationToken ct);

    /// <summary>Why a file can't be read whatever its type (its name or kind), or null.</summary>
    protected abstract string? Unsupported(CloudFile file);

    /// <summary>Whether a failure concerns this one file, so the others are still read.</summary>
    protected abstract bool ConcernsOneFile(string code);

    /// <summary>Where the file came from, for the run data.</summary>
    protected abstract JsonObject Source(string account, TSettings settings, CloudFile file);

    protected abstract Upload Stage(Guid workflowId, string fileName, UploadType type, byte[] content, string sha256, string actorId, DateTimeOffset now, string nodeId);

    protected abstract CloudStorageException Failure(string code);

    private readonly ILoggerFactory _loggers = loggers;
    private ILogger Logger => _loggers.CreateLogger(GetType());

    private string Code(string name) => $"{kind.Prefix}.{name}";

    public async Task<SftpPassResult> RunOnceAsync(CancellationToken ct)
    {
        int polled = 0, started = 0, rejected = 0, failed = 0;
        foreach (var step in await InputSteps.FindAsync(db, kind.NodeType, Parse, ct))
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            if (!step.Settings.CanPoll || !await TryTakePollAsync(step, ct))
            {
                continue; // not pollable as saved, not due, or another Worker is checking it
            }

            polled++;
            var tally = new Tally();
            string? failure = null;
            TimeSpan? pause = null;
            try
            {
                failure = await PollAsync(step, tally, ct);
            }
            catch (CloudStorageException ex)
            {
                (failure, pause) = (ex.Code, ex.RetryAfter);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = Code("poll_failed");
                CloudFolderLog.PollError(Logger, kind.Service, step.WorkflowKey, ex.GetType().Name);
            }

            await FinishPollAsync(step, tally, failure, pause);
            started += tally.Started;
            rejected += tally.Rejected;
            failed += failure is null ? 0 : 1;
        }

        return new SftpPassResult(polled, started, rejected, failed);
    }

    private sealed class Tally
    {
        public int Started;
        public int Rejected;
    }

    private async Task<bool> TryTakePollAsync(InputStep<TSettings> step, CancellationToken ct)
    {
        var (workflowId, nodeId) = (step.WorkflowId, step.NodeId);
        if (!await Watches.AnyAsync(w => w.WorkflowId == workflowId && w.NodeId == nodeId, ct))
        {
            Watches.Add(NewWatch(workflowId, nodeId, step.WorkflowKey, step.Settings.Connection));
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // another Worker created it at the same moment
            }

            db.ChangeTracker.Clear();
        }

        var now = clock.GetUtcNow();
        var due = now - step.Settings.Interval;
        var lockedUntil = now + options.Lease;
        return await Watches
            .Where(w => w.WorkflowId == workflowId && w.NodeId == nodeId
                        && (w.LockedUntil == null || w.LockedUntil < now) && (w.NotBefore == null || w.NotBefore <= now) && (w.LastPollAt == null || w.LastPollAt <= due))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct) == 1;
    }

    private async Task FinishPollAsync(InputStep<TSettings> step, Tally tally, string? failure, TimeSpan? pause)
    {
        db.ChangeTracker.Clear();
        var watch = await Watches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, CancellationToken.None);
        var now = clock.GetUtcNow();
        var connection = step.Settings.Connection;
        if (tally.Started > 0)
        {
            Audit(kind.FilesReceived, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection, started = tally.Started });
        }

        if (failure is null)
        {
            watch.Succeed(connection, tally.Started, now);
        }
        else
        {
            CloudFolderLog.PollFailed(Logger, kind.Service, step.WorkflowKey, failure);
            DateTimeOffset? notBefore = pause is { } p ? now + (p > MaxPause ? MaxPause : p) : null;
            if (watch.Fail(connection, failure, tally.Started, notBefore, now))
            {
                Audit(kind.PollFailed, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>One check of the folder. Returns the code of a file that could not be read while the others were (it is tried again next time), or null.</summary>
    private async Task<string?> PollAsync(InputStep<TSettings> step, Tally tally, CancellationToken ct)
    {
        var settings = step.Settings;
        await using var folder = await OpenAsync(settings, ct);
        var files = await folder.ListAsync(Math.Max(1, options.MaxEntries), ct);

        var known = await Items.AsNoTracking()
            .Where(i => i.WorkflowId == step.WorkflowId && i.NodeId == step.NodeId)
            .ToDictionaryAsync(i => i.ItemKey, StringComparer.Ordinal, ct);
        await FollowFolderAsync(step, folder.Account, files, known, ct);

        var now = clock.GetUtcNow();
        var due = files
            .Where(f => settings.Matches(f.FileName))
            .Select(f => (File: f, Known: known.GetValueOrDefault(CloudFileKeys.Item(folder.Account, settings.Container, f))))
            .Where(f => IsDue(f.File, f.Known, settings, now))
            .OrderBy(f => f.Known?.State == CloudFileState.Unread) // files not tried yet come first, then the ones tried longest ago
            .ThenBy(f => f.Known?.State == CloudFileState.Unread ? f.Known.UpdatedAt : f.File.Modified)
            .ThenBy(f => f.File.Name, StringComparer.Ordinal)
            .Take(Math.Max(1, options.MaxFilesPerPoll));

        string? unread = null;
        foreach (var (file, item) in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await TakeFileAsync(step, folder, file, item, tally, ct);
            }
            catch (CloudStorageException ex) when (ex.Code == Code("file_not_found") || ex.Code == Code("file_changed"))
            {
                // removed or replaced since it was listed; a replaced one is seen at the next check
            }
            catch (CloudStorageException ex) when (ConcernsOneFile(ex.Code))
            {
                unread ??= ex.Code; // this file only: the others are still read
                if (kind.UnreadLast)
                {
                    // Another version mark than a started file's: the version is what keeps two Workers from both starting a run (see Remember).
                    Remember(step, folder.Account, file, item, CloudFileState.Unread, CloudFileKeys.Hash(file.Version, "unread"));
                    await SaveUnlessRacedAsync(ct);
                }
            }
        }

        return unread;
    }

    /// <summary>
    /// The first successful look at a folder: unless the step runs existing files too, every file already there is remembered and never starts a run. All of
    /// them, whatever their type or age, so a later change of the pattern doesn't bring old files back.
    /// </summary>
    private async Task FollowFolderAsync(InputStep<TSettings> step, string account, IReadOnlyList<CloudFile> files, Dictionary<string, TItem> known, CancellationToken ct)
    {
        var watch = await Watches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, ct);
        var sourceKey = step.Settings.SourceKey(account);
        if (watch.SourceKey == sourceKey)
        {
            return;
        }

        var now = clock.GetUtcNow();
        if (!step.Settings.RunExisting)
        {
            foreach (var (key, file) in files.Select(f => (CloudFileKeys.Item(account, step.Settings.Container, f), f)).Where(f => !known.ContainsKey(f.Item1)))
            {
                var item = NewItem(step.WorkflowId, step.NodeId, key, CloudFileKeys.Version(file), CloudFileState.Existing, now);
                known.Add(item.ItemKey, item);
                Items.Add(item);
            }
        }

        watch.Follow(sourceKey);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private bool IsDue(CloudFile file, TItem? item, TSettings settings, DateTimeOffset now)
    {
        if (file.Modified > now - options.MinFileAge)
        {
            return false;
        }

        if (item is null || item.State == CloudFileState.Unread)
        {
            return true;
        }

        if (file.Archived)
        {
            return false; // a file Verso knows was archived: that is not a change of its content
        }

        // A refused file never ran, so a corrected version is tried whatever the step says about changed files.
        return item.Version != CloudFileKeys.Version(file)
               && (item.State == CloudFileState.Refused || settings.RunChanged);
    }

    private async Task TakeFileAsync(InputStep<TSettings> step, CloudFolder folder, CloudFile file, TItem? known, Tally tally, CancellationToken ct)
    {
        var settings = step.Settings;
        var types = settings.Types;
        var maxBytes = UploadRules.MaxBytes(settings.MaxSize, UploadRules.DefaultCeilingBytes);
        byte[]? content = null;
        var reason = Unsupported(file) is { } unsupported ? unsupported
            : file.Archived ? Code("archived")
            : UploadRules.Match(file.FileName, types) is null ? "upload.type_not_allowed"
            : file.Size > maxBytes ? "upload.too_large"
            : null;
        if (reason is null)
        {
            content = await folder.ReadAsync(file, maxBytes, ct);
            reason = content is null ? "upload.too_large" : UploadRules.Check(file.FileName, content, types)?.Code;
        }

        if (reason is null && !await StartRunAsync(step, folder.Account, file, known, content!, UploadRules.Match(file.FileName, types)!, tally, ct))
        {
            reason = "file.data_refused";
        }

        if (reason is null)
        {
            return;
        }

        // An archived file is refused as it is now: brought back online it has another version mark, and is tried again.
        Remember(step, folder.Account, file, known, CloudFileState.Refused, file.Archived ? CloudFileKeys.Hash(file.Version, "archived") : CloudFileKeys.Version(file));
        Audit(kind.FileRejected, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection = settings.Connection, reason });
        if (await SaveUnlessRacedAsync(ct))
        {
            tally.Rejected++;
        }
    }

    /// <summary>
    /// Stages the bytes as an upload and submits the run: the staged file, what Verso remembers about it and the run are committed together or not at all, so
    /// a file can't start two runs and none is lost. False when the run's data was refused.
    /// </summary>
    private async Task<bool> StartRunAsync(InputStep<TSettings> step, string account, CloudFile file, TItem? known, byte[] content, UploadType type, Tally tally, CancellationToken ct)
    {
        var upload = Stage(step.WorkflowId, UploadService.StoredName(file.FileName, type.Extension), type, content, DocumentKeys.Sha256Hex(content), actor.Id, clock.GetUtcNow(), step.NodeId);
        db.Uploads.Add(upload);
        Remember(step, account, file, known, CloudFileState.Started, CloudFileKeys.Version(file));

        Result<Submission> submitted;
        try
        {
            using var payload = UploadService.Payload(upload, content, type, source: (kind.DataKey, Source(account, step.Settings, file)));
            submitted = await new ExecutionService(db, jobs, actor, clock, _loggers.CreateLogger<ExecutionService>()).SubmitAsync(
                step.WorkflowKey, UploadService.KeyPrefix + upload.Id.ToString("N"), upload.Id.ToString("N"), new SubmitExecutionRequest(payload.RootElement), ct,
                startType: kind.NodeType, startNode: step.NodeId);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // another Worker took the same file first; nothing of this one was saved
            return true;
        }

        if (!submitted.IsSuccess)
        {
            db.ChangeTracker.Clear();
            return submitted.Error!.Code switch
            {
                "validation" => false,
                "workflow.inactive" or "workflow.not_published" or "workflow.not_found" => throw Failure(Code("workflow_unavailable")),
                _ => throw Failure(Code("run_not_started")),
            };
        }

        tally.Started++;
        upload.AttachExecution(submitted.Value!.Execution.ExecutionId);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            CloudFolderLog.AttachFailed(Logger, upload.Id, ex.GetType().Name); // the run exists; the Worker finds the file by the run's key
        }

        db.ChangeTracker.Clear();
        return true;
    }

    private void Remember(InputStep<TSettings> step, string account, CloudFile file, TItem? known, CloudFileState state, string version)
    {
        var now = clock.GetUtcNow();
        if (known is null)
        {
            Items.Add(NewItem(step.WorkflowId, step.NodeId, CloudFileKeys.Item(account, step.Settings.Container, file), version, state, now));
            return;
        }

        // The version read before is the concurrency token: if another Worker has advanced the row, this save changes nothing.
        var item = NewItem(known.WorkflowId, known.NodeId, known.ItemKey, known.Version, known.State, known.FirstSeenAt);
        Items.Attach(item);
        item.Advance(version, state, now);
    }

    private async Task<bool> SaveUnlessRacedAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            return false; // another Worker dealt with the same file
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private void Audit(string action, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, "Workflow", id.ToString(), actor.Id, actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));
}

internal static partial class CloudFolderLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Service} check for workflow {WorkflowKey} failed: {Code}")]
    public static partial void PollFailed(ILogger logger, string service, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Service} check for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    public static partial void PollError(ILogger logger, string service, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Linking upload {UploadId} to its run failed ({ErrorType}); the link is recovered by the run's key")]
    public static partial void AttachFailed(ILogger logger, Guid uploadId, string errorType);
}
