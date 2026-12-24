using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;
using Verso.Domain.Ingestion;
using Verso.Domain.Workflows;

namespace Verso.Application.Sftp;

/// <summary>What one pass did (for logs and tests).</summary>
public sealed record SftpPassResult(int Polled, int Started, int Rejected, int Failed);

/// <summary>The identity recorded on runs started from an SFTP folder.</summary>
public sealed class SftpInputUser : ICurrentUser
{
    public const string ActorId = "verso.sftp-folder";
    public const string ActorName = "SFTP folder";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>
/// The SFTP folder input's poll (ADR 0044), run by the Worker only. For every active workflow whose latest published version starts with an SFTP folder
/// input that names an SFTP connection, when its poll is due (the step's "Check for files") and no other Worker holds it:
/// <list type="number">
/// <item>checks the connection (active, "Allow workflows to read files" on, host key pinned, server allowed, secret readable) and signs in, the host key
/// compared before the login is sent;</item>
/// <item>lists the folder's regular files that match the pattern and were not changed in the last <see cref="SftpInputOptions.MinFileAge"/>; a file whose
/// run already exists (run key <c>sftp:&lt;32 hex&gt;</c>, from the connection, folder, name, size and time) is only moved again (the move failed last time);</item>
/// <item>for new files (at most <see cref="SftpInputOptions.MaxFilesPerPoll"/>): reads it (a JSON object is the run's data; XML and CSV become
/// <c>{ "content": "…" }</c> for a Parse step, as the Folder input does) and starts ONE run; then moves the file to the processed folder. A file that can't
/// start a run (too large, not a JSON object, another type, data over the limit) is audited <c>SftpFileRejected</c> and moved to the failed folder.</item>
/// </list>
/// A folder that can't be read fails the poll; <c>SftpPollFailed</c> is audited once per outage. File contents never go to logs or audit.
/// </summary>
public sealed partial class SftpFolderPolling(
    IVersoDbContext db, ISecretProtector secrets, ISftpClient client, SftpConnectionOptions connectionOptions, SftpInputOptions options,
    IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers, Ingestion.IArchiveReader? archives = null)
{
    public const string RunKeyPrefix = "sftp:";

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, started }</c> per poll that started runs: counts only.</summary>
        public const string FilesReceived = "SftpFilesReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: a file that started no run and was moved to the failed folder.</summary>
        public const string FileRejected = "SftpFileRejected";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed poll of an outage.</summary>
        public const string PollFailed = "SftpPollFailed";
    }

    private readonly ILogger _logger = loggers.CreateLogger<SftpFolderPolling>();
    private readonly SftpInputUser _actor = new();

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
                failure = "sftp.poll_failed";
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

    /// <summary>Active workflows whose latest published version starts with an SFTP folder input that names a connection.</summary>
    private async Task<List<(Guid WorkflowId, string WorkflowKey, SftpInputSettings Settings)>> InputWorkflowsAsync(CancellationToken ct)
    {
        var marker = $"\"{Workflows.NodeCatalog.SftpFolder}\"";
        var latest = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published
                        && v.VersionNumber == db.WorkflowVersions.Where(o => o.WorkflowId == v.WorkflowId && o.Status == WorkflowVersionStatus.Published).Max(o => o.VersionNumber)
                        && v.Definition.Contains(marker))
            .Join(db.Workflows.AsNoTracking().Where(w => w.IsActive), v => v.WorkflowId, w => w.Id, (v, w) => new { v.WorkflowId, w.Key, v.Definition })
            .ToListAsync(ct);

        var result = new List<(Guid, string, SftpInputSettings)>();
        foreach (var row in latest)
        {
            if (SftpInputNodes.StartStep(row.Definition) is { } node && SftpInputSettings.Parse(node.Config) is { } settings)
            {
                result.Add((row.WorkflowId, row.Key, settings));
            }
        }

        return result;
    }

    /// <summary>Creates the watch row when missing, then takes the poll with one conditional update: due, and not held by another Worker.</summary>
    private async Task<bool> TryTakePollAsync(Guid workflowId, string workflowKey, SftpInputSettings settings, CancellationToken ct)
    {
        if (!await db.SftpWatches.AnyAsync(w => w.WorkflowId == workflowId, ct))
        {
            db.SftpWatches.Add(SftpWatch.Start(workflowId, workflowKey, settings.Connection));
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
        var taken = await db.SftpWatches
            .Where(w => w.WorkflowId == workflowId && (w.LockedUntil == null || w.LockedUntil < now) && (w.LastPollAt == null || w.LastPollAt <= due))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct);
        return taken == 1;
    }

    private async Task FinishPollAsync(Guid workflowId, string workflowKey, string connectionKey, string? failure, int started, Counters counters)
    {
        db.ChangeTracker.Clear(); // a failed save above must not be retried here
        var watch = await db.SftpWatches.SingleAsync(w => w.WorkflowId == workflowId, CancellationToken.None);
        var now = clock.GetUtcNow();
        if (failure is null)
        {
            watch.Succeed(connectionKey, started, now);
            if (started > 0)
            {
                Audit(Actions.FilesReceived, "Workflow", workflowId, new { workflowKey, connection = connectionKey, started });
            }
        }
        else
        {
            counters.Failed++;
            LogPollFailed(_logger, workflowKey, failure);
            if (watch.Fail(connectionKey, failure, now))
            {
                Audit(Actions.PollFailed, "Workflow", workflowId, new { workflowKey, connection = connectionKey, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <returns>How many runs were started.</returns>
    private async Task<int> PollAsync(Guid workflowId, string workflowKey, SftpInputSettings settings, Counters counters, CancellationToken ct)
    {
        var connection = await db.SftpConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        var sftp = Settings(connection);
        await using var session = await client.OpenFolderAsync(sftp, ct);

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
                break; // the rest wait for the next poll
            }

            handled++;
            var content = file.Size > options.MaxFileBytes ? null : await session.ReadAsync(settings.Folder, file.Name, options.MaxFileBytes, ct);
            if (content is not null && settings.ZipOptions.Unpacks(file.Name) is { } archiveFormat)
            {
                // ADR 0072 (and addendum 1 for 7z and RAR): one run per file inside; the archive moves once, as one file. A second poll finds the same runs by their keys.
                var (zipRuns, zipProblem) = Ingestion.ZipInput.Prepare(file.Name, content, settings.ZipOptions, options.MaxFileBytes, DataOf, archiveFormat, archives);
                if (zipRuns is null)
                {
                    counters.Rejected++;
                    Audit(Actions.FileRejected, "Workflow", workflowId, new { workflowKey, connection = connection!.Key, reason = zipProblem!.Code });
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
                            Audit(Ingestion.ZipInput.UnpackedAction, "Workflow", workflowId, new
                            {
                                workflowKey, input = Workflows.NodeCatalog.SftpFolder, connection = connection!.Key, sha256 = Documents.DocumentKeys.Sha256Hex(content), format = Ingestion.ArchiveFormats.Code(archiveFormat),
                                size = content.LongLength, entries = zipRuns.Runs.Count, skipped = zipRuns.Skipped, unpackedBytes = zipRuns.UnpackedBytes,
                            });
                            await db.SaveChangesAsync(ct);
                            await MoveAsync(session, settings.Folder, file.Name, settings.ProcessedFolder, runKey, workflowKey, ct);
                            break;
                        case Start.Refused:
                            counters.Rejected++;
                            Audit(Actions.FileRejected, "Workflow", workflowId, new { workflowKey, connection = connection!.Key, reason = "file.data_refused" });
                            await db.SaveChangesAsync(ct);
                            await MoveAsync(session, settings.Folder, file.Name, settings.FailedFolder, runKey, workflowKey, ct);
                            break;
                        case Start.Raced:
                            break; // another Worker is starting them; it moves the ZIP
                    }
                }

                continue;
            }

            var (data, reason) = content is null ? (null, "file.too_large") : DataOf(file.Name, content);
            if (data is null)
            {
                counters.Rejected++;
                Audit(Actions.FileRejected, "Workflow", workflowId, new { workflowKey, connection = connection!.Key, reason });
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
                        Audit(Actions.FileRejected, "Workflow", workflowId, new { workflowKey, connection = connection!.Key, reason = "file.data_refused" });
                        await db.SaveChangesAsync(ct);
                        await MoveAsync(session, settings.Folder, file.Name, settings.FailedFolder, runKey, workflowKey, ct);
                        break;
                    case Start.Raced:
                        break; // another Worker started it at the same moment; it moves the file
                }
            }
        }

        return started;
    }

    /// <summary>The checks before any connection, in order; the secret is decrypted last.</summary>
    private SftpSettings Settings(SftpConnection? connection)
    {
        if (connection is null || !connection.IsActive)
        {
            throw new SftpInputException("sftp.connection_unavailable");
        }

        if (!connection.AllowReading)
        {
            throw new SftpInputException("sftp.reading_not_allowed");
        }

        if (!SftpRules.IsValidFingerprint(connection.HostKeyFingerprint))
        {
            throw new SftpInputException("sftp.host_key_not_pinned"); // never sign in to an unpinned server
        }

        if (!connectionOptions.Allows(connection.Host) || !SftpRules.IsValidHost(connection.Host))
        {
            throw new SftpInputException("sftp.server_not_allowed");
        }

        if (SftpUploadService.Decrypt(connection, secrets) is not { } credentials)
        {
            throw new SftpInputException("sftp.secret_unreadable");
        }

        return SftpUploadService.Settings(connection, credentials);
    }

    /// <summary>
    /// The run's data, as the Folder input makes it: a JSON object as it is; XML or CSV as <c>{ "content": "…" }</c>; an Excel workbook
    /// as the CSV text of its first sheet (ADR 0063). Otherwise a reason.
    /// </summary>
    internal static (JsonDocument? Data, string? Reason) DataOf(string fileName, byte[] content)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension == Ingestion.ExcelWorkbook.Extension)
        {
            var (csv, problem) = Ingestion.ExcelWorkbook.ToCsv(content);
            return csv is null
                ? (null, problem!.Code)
                : (JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = csv })), null);
        }

        if (Ingestion.FlatTextFile.IsFlatName(fileName))
        {
            // ADR 0069: untrimmed, with how it was sent (text or base64).
            var flat = Ingestion.FlatTextFile.Data(content);
            return flat is null ? (null, "file.empty") : (flat, null);
        }

        if (extension is ".xml" or ".csv")
        {
            var bytes = content.AsSpan();
            if (bytes.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
            {
                bytes = bytes[3..];
            }

            var text = new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(bytes).Trim();
            return text.Length == 0
                ? (null, "file.empty")
                : (JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = text })), null);
        }

        if (extension != ".json")
        {
            return (null, "file.unsupported_type");
        }

        try
        {
            var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = ExecutionService.MaxDataDepth + 1 });
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return (document, null);
            }

            document.Dispose();
        }
        catch (JsonException)
        {
            // not JSON
        }

        return (null, "file.invalid_json");
    }

    private enum Start
    {
        Started,
        Refused,
        Raced,
    }

    /// <summary>Submits the run. A run that already exists counts as started (an earlier poll started it, then failed to move the file).</summary>
    private async Task<Start> StartRunAsync(string workflowKey, string runKey, JsonElement data, CancellationToken ct)
    {
        var executions = new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            submitted = await executions.SubmitAsync(workflowKey, runKey, runKey[RunKeyPrefix.Length..], new SubmitExecutionRequest(data), ct, startType: Workflows.NodeCatalog.SftpFolder);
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
            "workflow.inactive" or "workflow.not_published" or "workflow.not_found" => throw new SftpInputException("sftp.workflow_unavailable"),
            "validation" => Start.Refused, // the data is over the size or depth limit: the file can never start a run
            _ => throw new SftpInputException("sftp.run_not_started"),
        };
    }

    /// <summary>Best effort: a failure is logged (code only) and retried at the next poll, which finds the run by its key.</summary>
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

    /// <summary><c>sftp:</c> and the first 32 hex characters of a SHA-256 of the connection, folder, name, size and change time: stable, and names nothing.</summary>
    public static string RunKey(string connectionKey, string folder, SftpRemoteFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return RunKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{connectionKey}\n{folder}\n{file.Name}\n{file.Size}\n{file.Modified.ToUnixTimeSeconds()}")))[..32];
    }

    private void Audit(string action, string entityType, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, entityType, id.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "SFTP folder poll for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "SFTP folder poll for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moving a file for workflow {WorkflowKey} failed ({Code}); the next poll tries again")]
    private static partial void LogMoveFailed(ILogger logger, string workflowKey, string code);
}
