using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Sftp;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;
using Verso.Domain.Workflows;

namespace Verso.Application.Ftps;

/// <summary>The Worker's FTPS folder input settings (section <c>FtpsInput</c>, ADR 0064): the same limits as the SFTP folder input.</summary>
public sealed class FtpsInputOptions
{
    public const string Section = "FtpsInput";

    public int MaxFilesPerPoll { get; set; } = 25;

    public int MaxListedPerPoll { get; set; } = 1000;

    public long MaxFileBytes { get; set; } = 10L * 1024 * 1024;

    public TimeSpan MinFileAge { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>The identity recorded on runs started from an FTPS folder.</summary>
public sealed class FtpsInputUser : ICurrentUser
{
    public const string ActorId = "verso.ftps-folder";
    public const string ActorName = "FTPS folder";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

internal static class FtpsInputNodes
{
    /// <summary>The FTPS folder input of a published definition (one of its inputs, ADR 0055), or null.</summary>
    public static WorkflowNode? StartStep(string definition) =>
        WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => n.Type == NodeCatalog.FtpsFolder);
}

/// <summary>
/// The FTPS folder input's poll (ADR 0064), run by the Worker only, with the rules of the SFTP folder input (ADR 0044, points 3 to 8): for every active
/// workflow whose latest published version has an FTPS folder input, when its poll is due and no other Worker holds it, checks the connection, signs in
/// (certificate checked first), lists the folder's settled files that match the pattern, starts ONE run per new file (run key <c>ftps:&lt;32 hex&gt;</c>)
/// and moves it to the processed folder, or to the failed folder when it can't start a run. File contents never go to logs or audit.
/// </summary>
public sealed partial class FtpsFolderPolling(
    IVersoDbContext db, ISecretProtector secrets, IFtpsClient client, FtpsConnectionOptions connectionOptions, FtpsInputOptions options,
    IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers, Ingestion.IArchiveReader? archives = null)
{
    public const string RunKeyPrefix = "ftps:";

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, started }</c> per poll that started runs: counts only.</summary>
        public const string FilesReceived = "FtpsFilesReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: a file that started no run and was moved to the failed folder.</summary>
        public const string FileRejected = "FtpsFileRejected";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed poll of an outage.</summary>
        public const string PollFailed = "FtpsPollFailed";
    }

    private readonly ILogger _logger = loggers.CreateLogger<FtpsFolderPolling>();
    private readonly FtpsInputUser _actor = new();

    public async Task<SftpPassResult> RunOnceAsync(CancellationToken ct)
    {
        var counters = new Counters();
        foreach (var (workflowId, workflowKey, settings) in await InputWorkflowsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            if (settings.Problems().Any() || !await TryTakePollAsync(workflowId, workflowKey, settings, ct))
            {
                continue; // not pollable as saved, not due, or another Worker is polling it
            }

            counters.Polled++;
            string? failure = null;
            var started = 0;
            try
            {
                started = await PollAsync(workflowId, workflowKey, settings, counters, ct);
            }
            catch (SftpInputException ex)
            {
                failure = ex.Code;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "ftps.poll_failed";
                LogPollError(_logger, workflowKey, ex.GetType().Name);
            }

            await FinishPollAsync(workflowId, workflowKey, settings.Connection, failure, started, counters);
        }

        return new SftpPassResult(counters.Polled, counters.Started, counters.Rejected, counters.Failed);
    }

    private sealed class Counters
    {
        public int Polled;
        public int Started;
        public int Rejected;
        public int Failed;
    }

    private async Task<List<(Guid WorkflowId, string WorkflowKey, SftpInputSettings Settings)>> InputWorkflowsAsync(CancellationToken ct)
    {
        var marker = $"\"{NodeCatalog.FtpsFolder}\"";
        var latest = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published
                        && v.VersionNumber == db.WorkflowVersions.Where(o => o.WorkflowId == v.WorkflowId && o.Status == WorkflowVersionStatus.Published).Max(o => o.VersionNumber)
                        && v.Definition.Contains(marker))
            .Join(db.Workflows.AsNoTracking().Where(w => w.IsActive), v => v.WorkflowId, w => w.Id, (v, w) => new { v.WorkflowId, w.Key, v.Definition })
            .ToListAsync(ct);

        var result = new List<(Guid, string, SftpInputSettings)>();
        foreach (var row in latest)
        {
            if (FtpsInputNodes.StartStep(row.Definition) is { } node && SftpInputSettings.Parse(node.Config) is { } settings)
            {
                result.Add((row.WorkflowId, row.Key, settings));
            }
        }

        return result;
    }

    private async Task<bool> TryTakePollAsync(Guid workflowId, string workflowKey, SftpInputSettings settings, CancellationToken ct)
    {
        if (!await db.FtpsWatches.AnyAsync(w => w.WorkflowId == workflowId, ct))
        {
            db.FtpsWatches.Add(FtpsWatch.Start(workflowId, workflowKey, settings.Connection));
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
        var due = now - settings.Interval;
        var lockedUntil = now + options.Lease;
        var taken = await db.FtpsWatches
            .Where(w => w.WorkflowId == workflowId && (w.LockedUntil == null || w.LockedUntil < now) && (w.LastPollAt == null || w.LastPollAt <= due))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct);
        return taken == 1;
    }

    private async Task FinishPollAsync(Guid workflowId, string workflowKey, string connectionKey, string? failure, int started, Counters counters)
    {
        db.ChangeTracker.Clear();
        var watch = await db.FtpsWatches.SingleAsync(w => w.WorkflowId == workflowId, CancellationToken.None);
        var now = clock.GetUtcNow();
        if (failure is null)
        {
            watch.Succeed(connectionKey, started, now);
            if (started > 0)
            {
                Audit(Actions.FilesReceived, workflowId, new { workflowKey, connection = connectionKey, started });
            }
        }
        else
        {
            counters.Failed++;
            LogPollFailed(_logger, workflowKey, failure);
            if (watch.Fail(connectionKey, failure, now))
            {
                Audit(Actions.PollFailed, workflowId, new { workflowKey, connection = connectionKey, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<int> PollAsync(Guid workflowId, string workflowKey, SftpInputSettings settings, Counters counters, CancellationToken ct)
    {
        var connection = await db.FtpsConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        var (ftps, code) = FtpsConnectionChecks.Settings(connection, connectionOptions, secrets, requireReading: true);
        if (code is not null)
        {
            throw new SftpInputException(code);
        }

        await using var session = await client.OpenFolderAsync(ftps!, ct);

        var oldest = clock.GetUtcNow() - options.MinFileAge;
        var listed = (await session.ListAsync(settings.Folder, Math.Max(1, options.MaxListedPerPoll), ct))
            .Where(f => settings.Matches(f.Name) && f.Modified <= oldest)
            .OrderBy(f => f.Modified).ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        var keys = listed.ToDictionary(f => f.Name, f => RunKey(connection!.Key, settings.Folder, f), StringComparer.Ordinal);
        var keyList = keys.Values.ToList();
        var existing = (await db.Executions.AsNoTracking()
                .Where(e => e.WorkflowId == workflowId && keyList.Contains(e.IdempotencyKey))
                .Select(e => e.IdempotencyKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var started = 0;
        var handled = 0;
        foreach (var file in listed)
        {
            ct.ThrowIfCancellationRequested();
            var runKey = keys[file.Name];
            if (existing.Contains(runKey))
            {
                await MoveAsync(session, settings.Folder, file.Name, settings.ProcessedFolder, runKey, workflowKey, ct); // the run exists; only the move failed before
                continue;
            }

            if (handled >= options.MaxFilesPerPoll)
            {
                break;
            }

            handled++;
            var content = file.Size > options.MaxFileBytes ? null : await session.ReadAsync(settings.Folder, file.Name, options.MaxFileBytes, ct);
            if (content is not null && settings.ZipOptions.Unpacks(file.Name) is { } archiveFormat)
            {
                // ADR 0072 (and addendum 1 for 7z and RAR): one run per file inside; the archive moves once, as one file. A second poll finds the same runs by their keys.
                var (zipRuns, zipProblem) = Ingestion.ZipInput.Prepare(file.Name, content, settings.ZipOptions, options.MaxFileBytes, SftpFolderPolling.DataOf, archiveFormat, archives);
                if (zipRuns is null)
                {
                    counters.Rejected++;
                    Audit(Actions.FileRejected, workflowId, new { workflowKey, connection = connection!.Key, reason = zipProblem!.Code });
                    await db.SaveChangesAsync(ct);
                    await MoveAsync(session, settings.Folder, file.Name, settings.FailedFolder, runKey, workflowKey, ct);
                    continue;
                }

                using (zipRuns)
                {
                    var outcome = Start.Started;
                    foreach (var run in zipRuns.Runs)
                    {
                        outcome = await StartRunAsync(workflowKey, Ingestion.ZipInput.EntryKey(RunKeyPrefix, runKey, run.Number), run.Data.RootElement, ct);
                        if (outcome != Start.Started)
                        {
                            break;
                        }
                    }

                    switch (outcome)
                    {
                        case Start.Started:
                            started += zipRuns.Runs.Count;
                            counters.Started += zipRuns.Runs.Count;
                            Audit(Ingestion.ZipInput.UnpackedAction, workflowId, new
                            {
                                workflowKey, input = NodeCatalog.FtpsFolder, connection = connection!.Key, sha256 = Documents.DocumentKeys.Sha256Hex(content), format = Ingestion.ArchiveFormats.Code(archiveFormat),
                                size = content.LongLength, entries = zipRuns.Runs.Count, skipped = zipRuns.Skipped, unpackedBytes = zipRuns.UnpackedBytes,
                            });
                            await db.SaveChangesAsync(ct);
                            await MoveAsync(session, settings.Folder, file.Name, settings.ProcessedFolder, runKey, workflowKey, ct);
                            break;
                        case Start.Refused:
                            counters.Rejected++;
                            Audit(Actions.FileRejected, workflowId, new { workflowKey, connection = connection!.Key, reason = "file.data_refused" });
                            await db.SaveChangesAsync(ct);
                            await MoveAsync(session, settings.Folder, file.Name, settings.FailedFolder, runKey, workflowKey, ct);
                            break;
                        case Start.Raced:
                            break;
                    }
                }

                continue;
            }

            var (data, reason) = content is null ? (null, "file.too_large") : SftpFolderPolling.DataOf(file.Name, content);
            if (data is null)
            {
                counters.Rejected++;
                Audit(Actions.FileRejected, workflowId, new { workflowKey, connection = connection!.Key, reason });
                await db.SaveChangesAsync(ct);
                await MoveAsync(session, settings.Folder, file.Name, settings.FailedFolder, runKey, workflowKey, ct);
                continue;
            }

            using (data)
            {
                switch (await StartRunAsync(workflowKey, runKey, data.RootElement, ct))
                {
                    case Start.Started:
                        started++;
                        counters.Started++;
                        await MoveAsync(session, settings.Folder, file.Name, settings.ProcessedFolder, runKey, workflowKey, ct);
                        break;
                    case Start.Refused:
                        counters.Rejected++;
                        Audit(Actions.FileRejected, workflowId, new { workflowKey, connection = connection!.Key, reason = "file.data_refused" });
                        await db.SaveChangesAsync(ct);
                        await MoveAsync(session, settings.Folder, file.Name, settings.FailedFolder, runKey, workflowKey, ct);
                        break;
                    case Start.Raced:
                        break;
                }
            }
        }

        return started;
    }

    private enum Start
    {
        Started,
        Refused,
        Raced,
    }

    private async Task<Start> StartRunAsync(string workflowKey, string runKey, JsonElement data, CancellationToken ct)
    {
        var executions = new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            submitted = await executions.SubmitAsync(workflowKey, runKey, runKey[RunKeyPrefix.Length..], new SubmitExecutionRequest(data), ct, startType: NodeCatalog.FtpsFolder);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return Start.Raced;
        }

        if (submitted.IsSuccess)
        {
            return Start.Started;
        }

        db.ChangeTracker.Clear();
        return submitted.Error!.Code switch
        {
            "workflow.inactive" or "workflow.not_published" or "workflow.not_found" => throw new SftpInputException("ftps.workflow_unavailable"),
            "validation" => Start.Refused,
            _ => throw new SftpInputException("ftps.run_not_started"),
        };
    }

    private async Task MoveAsync(ISftpFolderSession session, string folder, string name, string toFolder, string runKey, string workflowKey, CancellationToken ct)
    {
        try
        {
            await session.MoveAsync(folder, name, toFolder, OtherName(name, runKey), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogMoveFailed(_logger, workflowKey, ex is SftpInputException s ? s.Code : ex.GetType().Name);
        }
    }

    /// <summary>The name used when the target folder already has a file of that name: the run key's 8 first hex characters before the extension.</summary>
    internal static string OtherName(string name, string runKey)
    {
        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        return $"{stem}-{runKey[RunKeyPrefix.Length..(RunKeyPrefix.Length + 8)]}{extension}";
    }

    /// <summary><c>ftps:</c> and the first 32 hex characters of a SHA-256 of the connection, folder, name, size and change time: stable, and names nothing.</summary>
    public static string RunKey(string connectionKey, string folder, SftpRemoteFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return RunKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{connectionKey}\n{folder}\n{file.Name}\n{file.Size}\n{file.Modified.ToUnixTimeSeconds()}")))[..32];
    }

    private void Audit(string action, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, "Workflow", id.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "FTPS folder poll for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "FTPS folder poll for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moving a file for workflow {WorkflowKey} failed ({Code}); the next poll tries again")]
    private static partial void LogMoveFailed(ILogger logger, string workflowKey, string code);
}
