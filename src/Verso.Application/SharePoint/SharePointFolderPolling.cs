using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Application.Mail;
using Verso.Application.Sftp;
using Verso.Application.Uploads;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.SharePoint;

/// <summary>The settings of a SharePoint folder input (ADR 0097), read from its config.</summary>
public sealed record SharePointInputSettings(
    string Connection, string Site, string Library, string Folder, string Pattern, string Accept, string MaxSize, TimeSpan Interval, bool RunExisting, bool RunChanged)
{
    /// <summary>The shortest custom check interval: every check signs in and reads the whole folder.</summary>
    public const int MinCustomPollMs = 60_000;

    public const string ExistingRun = "run";
    public const string ChangedRunAgain = "run-again";

    public static SharePointInputSettings Parse(JsonElement config)
    {
        var poll = SftpInputSettings.IntervalOf(Text(config, "poll"), Integer(config, "pollMs"));
        return new(
            Text(config, "connection"), SharePointRules.NormaliseSite(Text(config, "site")) ?? Text(config, "site"), Text(config, "library"), Text(config, "folder").Trim('/'),
            Text(config, "pattern"), Text(config, "accept"), Text(config, "maxSize"), poll < TimeSpan.FromMilliseconds(MinCustomPollMs) ? TimeSpan.FromMilliseconds(MinCustomPollMs) : poll,
            Text(config, "existing") == ExistingRun, Text(config, "changed") == ChangedRunAgain);
    }

    /// <summary>The design-time problems of the step, as (setting, message); none when it can poll. Empty required settings are the schema's to report.</summary>
    public IEnumerable<(string Field, string Message)> Problems()
    {
        if (Site.Length > 0 && SharePointRules.NormaliseSite(Site) is null)
        {
            yield return ("site", "Choose one of the connection's sites, such as https://bank.sharepoint.com/sites/Loans.");
        }

        if (Library.Length > 0 && !SharePointRules.IsValidLibrary(Library))
        {
            yield return ("library", "Enter the library's name as SharePoint shows it, such as Documents: a name, not a path or an address.");
        }

        if (!SharePointRules.IsValidFolder(Folder))
        {
            yield return ("folder", "Enter a folder inside the library such as Inbound/Loans, or leave it empty for the top of the library. No . or .. parts.");
        }

        if (!SharePointRules.IsValidPattern(Pattern))
        {
            yield return ("pattern", "A file pattern such as *.pdf, with the wildcards * and ?.");
        }

        if (Accept.Length > 0)
        {
            if (UploadRules.ValidateAccept(Accept) is { } problem)
            {
                yield return ("accept", problem);
            }
            else if (UploadRules.InsideZip(Types).Count != Types.Count)
            {
                yield return ("accept", "ZIP, 7Z and RAR files can't be read from SharePoint. List the other types only.");
            }
        }
    }

    /// <summary>Whether the Worker can poll with these settings: nothing missing and no problem.</summary>
    public bool CanPoll => Connection.Length > 0 && Site.Length > 0 && Library.Length > 0 && Accept.Length > 0 && !Problems().Any();

    public IReadOnlyList<UploadType> Types => UploadRules.ParseAccept(Accept);

    /// <summary>Whether a file name matches the step's pattern (case-insensitive; no pattern matches every file).</summary>
    public bool Matches(string fileName) =>
        Pattern.Length == 0 || Regex.IsMatch(fileName, "^" + Regex.Escape(Pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));

    /// <summary>A fingerprint of the folder that is read; names are compared ignoring case, as SharePoint does.</summary>
    public string SourceKey => SharePointFolderPolling.Hash(Site.ToLowerInvariant(), Library.ToLowerInvariant(), Folder.ToLowerInvariant());

    private static int? Integer(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>The Worker's SharePoint folder input settings (section <c>SharePointInput</c>).</summary>
public sealed class SharePointInputOptions
{
    public const string Section = "SharePointInput";

    /// <summary>Files read per folder per check; the rest wait for the next check.</summary>
    public int MaxFilesPerPoll { get; set; } = 25;

    /// <summary>The most files and folders a watched folder may hold; a larger one fails the check instead of missing files.</summary>
    public int MaxEntries { get; set; } = 5000;

    /// <summary>A new file changed more recently than this may still be being written.</summary>
    public TimeSpan MinFileAge { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>A known file that changed waits until it has been left alone this long: Office saves often while someone edits.</summary>
    public TimeSpan MinChangedAge { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a Worker holds a folder it is checking; after that another Worker may check it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>The identity recorded on runs started from a SharePoint folder.</summary>
public sealed class SharePointInputUser : ICurrentUser
{
    public const string ActorId = "verso.sharepoint-folder";
    public const string ActorName = "SharePoint folder";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>
/// The SharePoint folder input's poll (ADR 0097, point 3), run by the Worker only: for every active workflow whose latest published version has such a step,
/// when its check is due and no other Worker holds it, checks the connection and the site, signs in, lists the folder and starts one run per new file. The
/// files stay where they are; <c>ingestion.SharePointItems</c> remembers them, each row saved together with its run. File names, contents and tokens never
/// go to logs or audit.
/// </summary>
public sealed partial class SharePointFolderPolling(
    IVersoDbContext db, ISecretProtector secrets, ISharePointClient client, SharePointInputOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
{
    /// <summary>The run data's key for where the file came from.</summary>
    public const string DataKey = "sharepoint";

    /// <summary>The longest pause taken from an answer's Retry-After, so a wrong one can't stop a step for good.</summary>
    private static readonly TimeSpan MaxPause = TimeSpan.FromHours(24);

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, started }</c> per check that started runs: counts only.</summary>
        public const string FilesReceived = "SharePointFilesReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: a file that started no run.</summary>
        public const string FileRejected = "SharePointFileRejected";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed check of an outage.</summary>
        public const string PollFailed = "SharePointPollFailed";
    }

    private readonly ILogger _logger = loggers.CreateLogger<SharePointFolderPolling>();
    private readonly SharePointInputUser _actor = new();

    public async Task<SftpPassResult> RunOnceAsync(CancellationToken ct)
    {
        int polled = 0, started = 0, rejected = 0, failed = 0;
        foreach (var step in await InputSteps.FindAsync(db, NodeCatalog.SharePointFolder, SharePointInputSettings.Parse, ct))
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
            catch (SharePointException ex)
            {
                (failure, pause) = (ex.Code, ex.RetryAfter);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "sharepoint.poll_failed";
                LogPollError(_logger, step.WorkflowKey, ex.GetType().Name);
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

    private async Task<bool> TryTakePollAsync(InputStep<SharePointInputSettings> step, CancellationToken ct)
    {
        var (workflowId, nodeId) = (step.WorkflowId, step.NodeId);
        if (!await db.SharePointWatches.AnyAsync(w => w.WorkflowId == workflowId && w.NodeId == nodeId, ct))
        {
            db.SharePointWatches.Add(SharePointWatch.Start(workflowId, nodeId, step.WorkflowKey, step.Settings.Connection));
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
        return await db.SharePointWatches
            .Where(w => w.WorkflowId == workflowId && w.NodeId == nodeId
                        && (w.LockedUntil == null || w.LockedUntil < now) && (w.NotBefore == null || w.NotBefore <= now) && (w.LastPollAt == null || w.LastPollAt <= due))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct) == 1;
    }

    private async Task FinishPollAsync(InputStep<SharePointInputSettings> step, Tally tally, string? failure, TimeSpan? pause)
    {
        db.ChangeTracker.Clear();
        var watch = await db.SharePointWatches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, CancellationToken.None);
        var now = clock.GetUtcNow();
        var connection = step.Settings.Connection;
        if (tally.Started > 0)
        {
            Audit(Actions.FilesReceived, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection, started = tally.Started });
        }

        if (failure is null)
        {
            watch.Succeed(connection, tally.Started, now);
        }
        else
        {
            LogPollFailed(_logger, step.WorkflowKey, failure);
            DateTimeOffset? notBefore = pause is { } p ? now + (p > MaxPause ? MaxPause : p) : null;
            if (watch.Fail(connection, failure, tally.Started, notBefore, now))
            {
                Audit(Actions.PollFailed, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>One check of the folder. Returns the code of a file that could not be read while the others were (it is tried again next time), or null.</summary>
    private async Task<string?> PollAsync(InputStep<SharePointInputSettings> step, Tally tally, CancellationToken ct)
    {
        var settings = step.Settings;
        var connection = await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        await using var session = await client.OpenAsync(SharePointConnectionChecks.Settings(connection, secrets, settings.Site), ct);
        var files = await session.ListFolderAsync(settings.Site, settings.Library, settings.Folder, Math.Max(1, options.MaxEntries), ct);

        var known = await db.SharePointItems.AsNoTracking()
            .Where(i => i.WorkflowId == step.WorkflowId && i.NodeId == step.NodeId)
            .ToDictionaryAsync(i => i.ItemKey, StringComparer.Ordinal, ct);
        await FollowFolderAsync(step, files, known, ct);

        var now = clock.GetUtcNow();
        var due = files
            .Where(f => settings.Matches(f.Name) && IsDue(f, known.GetValueOrDefault(ItemKey(f)), settings, now))
            .OrderBy(f => f.Modified).ThenBy(f => f.Id, StringComparer.Ordinal)
            .Take(Math.Max(1, options.MaxFilesPerPoll));

        string? unread = null;
        foreach (var file in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await TakeFileAsync(step, session, file, known.GetValueOrDefault(ItemKey(file)), tally, ct);
            }
            catch (SharePointException ex) when (ex.Code == "sharepoint.file_not_found")
            {
                // removed since it was listed
            }
            catch (SharePointException ex) when (ex.Code is "sharepoint.redirect_refused" or "sharepoint.access_denied")
            {
                unread ??= ex.Code; // this file only: the others are still read
            }
        }

        return unread;
    }

    /// <summary>
    /// The first successful look at a folder: unless the step runs existing files too, every file already there is remembered and never starts a run. All of
    /// them, whatever their type or age, so a later change of the pattern doesn't bring old files back.
    /// </summary>
    private async Task FollowFolderAsync(InputStep<SharePointInputSettings> step, IReadOnlyList<SharePointFile> files, Dictionary<string, SharePointItem> known, CancellationToken ct)
    {
        var watch = await db.SharePointWatches.SingleAsync(w => w.WorkflowId == step.WorkflowId && w.NodeId == step.NodeId, ct);
        if (watch.SourceKey == step.Settings.SourceKey)
        {
            return;
        }

        var now = clock.GetUtcNow();
        if (!step.Settings.RunExisting)
        {
            foreach (var file in files.Where(f => !known.ContainsKey(ItemKey(f))))
            {
                var item = SharePointItem.Record(step.WorkflowId, step.NodeId, ItemKey(file), VersionKey(file), SharePointItemState.Existing, now);
                known.Add(item.ItemKey, item);
                db.SharePointItems.Add(item);
            }
        }

        watch.Follow(step.Settings.SourceKey);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private bool IsDue(SharePointFile file, SharePointItem? item, SharePointInputSettings settings, DateTimeOffset now)
    {
        if (item is null)
        {
            return file.Modified <= now - options.MinFileAge;
        }

        // A refused file never ran, so a corrected version is tried whatever the step says about changed files.
        return item.Version != VersionKey(file)
               && (item.State == SharePointItemState.Refused || settings.RunChanged)
               && file.Modified <= now - options.MinChangedAge;
    }

    private async Task TakeFileAsync(InputStep<SharePointInputSettings> step, ISharePointSession session, SharePointFile file, SharePointItem? known, Tally tally, CancellationToken ct)
    {
        var settings = step.Settings;
        var types = settings.Types;
        var maxBytes = UploadRules.MaxBytes(settings.MaxSize, UploadRules.DefaultCeilingBytes);
        byte[]? content = null;
        var reason = file.Malware ? "file.malware"
            : UploadRules.Match(file.Name, types) is null ? "upload.type_not_allowed"
            : file.Size > maxBytes ? "upload.too_large"
            : null;
        if (reason is null)
        {
            content = await session.ReadAsync(file, maxBytes, ct);
            reason = content is null ? "upload.too_large" : UploadRules.Check(file.Name, content, types)?.Code;
        }

        if (reason is null && !await StartRunAsync(step, file, known, content!, UploadRules.Match(file.Name, types)!, tally, ct))
        {
            reason = "file.data_refused";
        }

        if (reason is null)
        {
            return;
        }

        Remember(step, file, known, SharePointItemState.Refused);
        Audit(Actions.FileRejected, step.WorkflowId, new { workflowKey = step.WorkflowKey, connection = settings.Connection, reason });
        if (await SaveUnlessRacedAsync(ct))
        {
            tally.Rejected++;
        }
    }

    /// <summary>
    /// Stages the bytes as an upload and submits the run: the staged file, what Verso remembers about it and the run are committed together or not at all, so
    /// a file can't start two runs and none is lost. False when the run's data was refused.
    /// </summary>
    private async Task<bool> StartRunAsync(
        InputStep<SharePointInputSettings> step, SharePointFile file, SharePointItem? known, byte[] content, UploadType type, Tally tally, CancellationToken ct)
    {
        var settings = step.Settings;
        var upload = Upload.StageSharePoint(step.WorkflowId, UploadService.StoredName(file.Name, type.Extension), type.Extension, type.ContentType, content,
            DocumentKeys.Sha256Hex(content), _actor.Id, clock.GetUtcNow(), step.NodeId);
        db.Uploads.Add(upload);
        Remember(step, file, known, SharePointItemState.Started);

        var source = new JsonObject
        {
            ["site"] = settings.Site,
            ["library"] = settings.Library,
            ["folder"] = settings.Folder,
            ["name"] = file.Name,
            ["modifiedAt"] = file.Modified.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        Result<Submission> submitted;
        try
        {
            using var payload = UploadService.Payload(upload, content, type, sharePoint: source);
            submitted = await new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>()).SubmitAsync(
                step.WorkflowKey, UploadService.KeyPrefix + upload.Id.ToString("N"), upload.Id.ToString("N"), new SubmitExecutionRequest(payload.RootElement), ct,
                startType: NodeCatalog.SharePointFolder, startNode: step.NodeId);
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
                "workflow.inactive" or "workflow.not_published" or "workflow.not_found" => throw new SharePointException("sharepoint.workflow_unavailable"),
                _ => throw new SharePointException("sharepoint.run_not_started"),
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
            LogAttachFailed(_logger, upload.Id, ex.GetType().Name); // the run exists; the Worker finds the file by the run's key
        }

        db.ChangeTracker.Clear();
        return true;
    }

    private void Remember(InputStep<SharePointInputSettings> step, SharePointFile file, SharePointItem? known, SharePointItemState state)
    {
        var now = clock.GetUtcNow();
        if (known is null)
        {
            db.SharePointItems.Add(SharePointItem.Record(step.WorkflowId, step.NodeId, ItemKey(file), VersionKey(file), state, now));
            return;
        }

        // The version read before is the concurrency token: if another Worker has advanced the row, this save changes nothing.
        var item = SharePointItem.Record(known.WorkflowId, known.NodeId, known.ItemKey, known.Version, known.State, known.FirstSeenAt);
        db.SharePointItems.Attach(item);
        item.Advance(VersionKey(file), state, now);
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

    internal static string ItemKey(SharePointFile file) => Hash(file.DriveId, file.Id);

    internal static string VersionKey(SharePointFile file) => Hash(file.Version);

    internal static string Hash(params string[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));

    private void Audit(string action, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, "Workflow", id.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "SharePoint folder check for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "SharePoint folder check for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Linking upload {UploadId} to its run failed ({ErrorType}); the link is recovered by the run's key")]
    private static partial void LogAttachFailed(ILogger logger, Guid uploadId, string errorType);
}
