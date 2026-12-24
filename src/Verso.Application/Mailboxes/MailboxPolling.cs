using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Uploads;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Connections;
using Verso.Domain.Ingestion;
using Verso.Domain.Workflows;

namespace Verso.Application.Mailboxes;

/// <summary>What one pass did (for logs and tests).</summary>
public sealed record MailboxPassResult(int Polled, int Started, int Rejected, int Failed);

/// <summary>
/// The Email inbox step's mailbox poll (ADR 0024), run by the Worker only. For every active workflow whose latest published version starts with an
/// Email inbox step that names a mailbox connection, when its poll is due and no other Worker holds it:
/// <list type="number">
/// <item>checks the connection (active, "Allow workflows to read this mailbox" on, server allowed, secret readable) and signs in;</item>
/// <item>lists unprocessed messages; a message whose run already exists (run key <c>mail:&lt;32 hex&gt;</c>, derived from the connection, folder and
/// provider id) is only marked processed again (the marking failed last time);</item>
/// <item>for new messages that pass the step's filters (at most <see cref="MailboxPollingOptions.MaxMessagesPerPoll"/>): reads the message, checks
/// each attachment by type, leading bytes and size, stages the accepted ones in <c>ingestion.MailAttachments</c> and starts ONE run whose data
/// holds the sender, recipients, subject, date, text and attachment references (never bytes); the staged rows, the run and the
/// <c>EmailReceived</c> audit entry are saved together; only then is the message marked processed.</item>
/// </list>
/// A message that can't be read (too large, malformed) is audited <c>EmailRejected</c>, marked processed, and starts no run. A mailbox that can't be
/// read fails the poll; <c>MailboxPollFailed</c> is audited once per outage. Mail content never goes to logs or audit: only counts, keys and codes.
/// </summary>
public sealed partial class MailboxPolling(
    IVersoDbContext db, ISecretProtector secrets, MailboxReaders readers, MailboxConnectionOptions connectionOptions, MailboxPollingOptions options,
    IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers, Ingestion.IArchiveReader? archives = null)
{
    public const string RunKeyPrefix = "mail:";

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, attachments, rejectedAttachments }</c> on the run: counts only.</summary>
        public const string EmailReceived = "EmailReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: a message that started no run.</summary>
        public const string EmailRejected = "EmailRejected";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed poll of an outage.</summary>
        public const string MailboxPollFailed = "MailboxPollFailed";
    }

    private const int MaxSubject = 500;
    private const int MaxAddress = 254;
    private const int MaxRecipients = 50;

    private static readonly JsonSerializerOptions PayloadJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly ILogger _logger = loggers.CreateLogger<MailboxPolling>();
    private readonly MailboxUser _actor = new();

    public async Task<MailboxPassResult> RunOnceAsync(CancellationToken ct)
    {
        var counters = new Counters();
        foreach (var (workflowId, workflowKey, settings) in await InboxWorkflowsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            if (!await TryTakePollAsync(workflowId, workflowKey, settings.Connection, ct))
            {
                continue; // not due, or another Worker is polling it
            }

            counters.Polled++;
            string? failure = null;
            var started = 0;
            try
            {
                started = await PollAsync(workflowId, workflowKey, settings, counters, ct);
            }
            catch (MailboxException ex)
            {
                failure = ex.Code;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = "mailbox.poll_failed";
                LogPollError(_logger, workflowKey, ex.GetType().Name);
            }

            await FinishPollAsync(workflowId, workflowKey, settings.Connection, failure, started, counters, ct);
        }

        await ExpireAttachmentsAsync(ct);
        return new MailboxPassResult(counters.Polled, counters.Started, counters.Rejected, counters.Failed);
    }

    private sealed class Counters
    {
        public int Polled;
        public int Started;
        public int Rejected;
        public int Failed;
    }

    /// <summary>Active workflows whose latest published version starts with an Email inbox step that names a connection.</summary>
    private async Task<List<(Guid WorkflowId, string WorkflowKey, EmailInboxSettings Settings)>> InboxWorkflowsAsync(CancellationToken ct)
    {
        var marker = $"\"{NodeCatalog.EmailInbox}\"";
        var latest = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published
                        && v.VersionNumber == db.WorkflowVersions.Where(o => o.WorkflowId == v.WorkflowId && o.Status == WorkflowVersionStatus.Published).Max(o => o.VersionNumber)
                        && v.Definition.Contains(marker))
            .Join(db.Workflows.AsNoTracking().Where(w => w.IsActive), v => v.WorkflowId, w => w.Id, (v, w) => new { v.WorkflowId, w.Key, v.Definition })
            .ToListAsync(ct);

        var result = new List<(Guid, string, EmailInboxSettings)>();
        foreach (var row in latest)
        {
            if (EmailInboxNodes.StartStep(row.Definition) is { } node && EmailInboxSettings.Parse(node.Config, UploadRules.DefaultCeilingBytes) is { } settings)
            {
                result.Add((row.WorkflowId, row.Key, settings));
            }
        }

        return result;
    }

    /// <summary>Creates the watch row when missing, then takes the poll with one conditional update: due, and not held by another Worker.</summary>
    private async Task<bool> TryTakePollAsync(Guid workflowId, string workflowKey, string connectionKey, CancellationToken ct)
    {
        if (!await db.MailboxWatches.AnyAsync(w => w.WorkflowId == workflowId, ct))
        {
            db.MailboxWatches.Add(MailboxWatch.Start(workflowId, workflowKey, connectionKey));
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
        var due = now - options.EffectiveInterval;
        var lockedUntil = now + options.Lease;
        var taken = await db.MailboxWatches
            .Where(w => w.WorkflowId == workflowId && (w.LockedUntil == null || w.LockedUntil < now) && (w.LastPollAt == null || w.LastPollAt <= due))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, lockedUntil), ct);
        return taken == 1;
    }

    private async Task FinishPollAsync(Guid workflowId, string workflowKey, string connectionKey, string? failure, int started, Counters counters, CancellationToken ct)
    {
        db.ChangeTracker.Clear(); // a failed save above must not be retried here
        var watch = await db.MailboxWatches.SingleAsync(w => w.WorkflowId == workflowId, CancellationToken.None);
        var now = clock.GetUtcNow();
        if (failure is null)
        {
            watch.Succeed(connectionKey, started, now);
        }
        else
        {
            counters.Failed++;
            LogPollFailed(_logger, workflowKey, failure);
            if (watch.Fail(connectionKey, failure, now))
            {
                Audit(Actions.MailboxPollFailed, "Workflow", workflowId, new { workflowKey, connection = connectionKey, code = failure });
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <returns>How many runs were started.</returns>
    private async Task<int> PollAsync(Guid workflowId, string workflowKey, EmailInboxSettings settings, Counters counters, CancellationToken ct)
    {
        var connection = await db.MailboxConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        var mailbox = Settings(connection, settings);
        await using var session = await readers.OpenAsync(mailbox, settings.Folder, ct);

        var listed = await session.ListAsync(Math.Max(1, options.MaxListedPerPoll), ct);
        var keys = listed.ToDictionary(m => m.Id, m => RunKey(connection!.Key, settings.Folder, m.Id), StringComparer.Ordinal);
        var keyList = keys.Values.ToList();
        var existing = (await db.Executions.AsNoTracking()
                .Where(e => e.WorkflowId == workflowId && keyList.Contains(e.IdempotencyKey))
                .Select(e => e.IdempotencyKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var after = AfterFor(connection!.Provider, settings.After);
        var started = 0;
        foreach (var summary in listed)
        {
            ct.ThrowIfCancellationRequested();
            var runKey = keys[summary.Id];
            if (existing.Contains(runKey))
            {
                await MarkAsync(session, summary.Id, after, settings, workflowKey, ct); // the run exists; only the marking failed before
                continue;
            }

            if (started >= options.MaxMessagesPerPoll || !settings.Matches(summary))
            {
                continue; // left untouched: over this poll's limit, or not for this workflow
            }

            var fetched = await session.FetchAsync(summary.Id, options.MaxMessageBytes, ct);
            if (fetched.Content is not { } content)
            {
                counters.Rejected++;
                Audit(Actions.EmailRejected, "Workflow", workflowId, new { workflowKey, connection = connection.Key, reason = fetched.RejectCode });
                await db.SaveChangesAsync(ct);
                await MarkAsync(session, summary.Id, after, settings, workflowKey, ct);
                continue;
            }

            if (await StartRunAsync(workflowId, workflowKey, connection.Key, runKey, settings, content, ct))
            {
                started++;
                counters.Started++;
                await MarkAsync(session, summary.Id, after, settings, workflowKey, ct);
            }
        }

        return started;
    }

    /// <summary>The checks before any connection, in order; the secret is decrypted last.</summary>
    private MailboxSettings Settings(MailboxConnection? connection, EmailInboxSettings settings)
    {
        if (connection is null || !connection.IsActive)
        {
            throw new MailboxException("mailbox.connection_unavailable");
        }

        if (!connection.AllowReading)
        {
            throw new MailboxException("mailbox.reading_not_allowed");
        }

        if (settings.After == MailAfter.Delete && connection.Provider != MailboxProviders.Pop3)
        {
            throw new MailboxException("mailbox.setting_invalid");
        }

        if (MailboxProviders.UsesServer(connection.Provider) && connectionOptions.AllowedServers.Length > 0
            && !connectionOptions.AllowedServers.Contains(connection.Server, StringComparer.OrdinalIgnoreCase))
        {
            throw new MailboxException("mailbox.server_not_allowed");
        }

        var secret = connection.SecretProtected is null ? null : secrets.Unprotect(connection.SecretProtected, MailboxConnectionContexts.For(connection.Key));
        if (string.IsNullOrEmpty(secret))
        {
            throw new MailboxException("mailbox.secret_unreadable");
        }

        return new MailboxSettings(connection.Provider, connection.Address, connection.Server, connection.Port, connection.Security, connection.UserName,
            connection.TenantId, connection.ClientId, secret, TimeSpan.FromSeconds(connection.TimeoutSeconds));
    }

    /// <summary>POP3 has no folders and no read flag: a message there is left on the server (its run key stops a second run) unless the step says delete.</summary>
    private static MailAfter? AfterFor(string provider, MailAfter wanted) =>
        provider == MailboxProviders.Pop3 ? (wanted == MailAfter.Delete ? MailAfter.Delete : null) : wanted;

    /// <summary>Best effort: a failure is logged (key and error type only) and retried at the next poll, which finds the run by its key.</summary>
    private async Task MarkAsync(IMailboxSession session, string id, MailAfter? after, EmailInboxSettings settings, string workflowKey, CancellationToken ct)
    {
        if (after is not { } action)
        {
            return;
        }

        try
        {
            await session.MarkProcessedAsync(id, action, settings.ProcessedFolder, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogMarkFailed(_logger, workflowKey, ex is MailboxException m ? m.Code : ex.GetType().Name);
        }
    }

    /// <summary>An attachment's name as listed among the rejected ones: sanitised, with its own extension or <c>.bin</c>.</summary>
    private static string Label(string? fileName) =>
        UploadRules.SafeFileName(Path.GetFileNameWithoutExtension(fileName ?? ""), Path.GetExtension(fileName ?? "").ToLowerInvariant() is { Length: > 1 and <= 8 } e ? e : ".bin");

    /// <summary>
    /// Stages the accepted attachments and submits the run; both commit together, or nothing is kept. A ZIP the step accepts is replaced by the
    /// files inside it (ADR 0072), numbered in place among the attachments.
    /// </summary>
    private async Task<bool> StartRunAsync(Guid workflowId, string workflowKey, string connectionKey, string runKey, EmailInboxSettings settings, MailContent content, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var staged = new List<MailAttachment>();
        var accepted = new JsonArray();
        var rejected = new JsonArray();
        if (settings.Attachments)
        {
            var position = 0;
            var counted = 0;
            var inside = UploadRules.InsideZip(settings.Accept);
            foreach (var attachment in content.Attachments)
            {
                var attachmentLabel = Label(attachment.Name);
                if (counted < options.MaxAttachmentsPerEmail && attachment.Content.LongLength <= settings.MaxAttachmentBytes
                    && Ingestion.ArchiveFormats.Of(attachment.Name) is { } archiveFormat && UploadRules.AcceptsArchive(settings.Accept, archiveFormat)
                    && UploadRules.Check(attachment.Name ?? "", attachment.Content, settings.Accept) is null)
                {
                    // ADR 0072 (and addendum 1 for 7z and RAR): an accepted archive is replaced, in place, by the files inside it; each is checked like an attachment of its own.
                    var (entries, zipProblem) = Ingestion.ArchivePackage.Unpack(archiveFormat, attachment.Content, new Ingestion.ZipLimits(settings.MaxAttachmentBytes), archives);
                    if (entries is null)
                    {
                        counted++;
                        rejected.Add(new JsonObject { ["name"] = attachmentLabel, ["reason"] = zipProblem!.Code });
                        continue;
                    }

                    Audit(Ingestion.ZipInput.UnpackedAction, "Workflow", workflowId, new
                    {
                        workflowKey, input = NodeCatalog.EmailInbox, connection = connectionKey, sha256 = DocumentKeys.Sha256Hex(attachment.Content), format = Ingestion.ArchiveFormats.Code(archiveFormat),
                        size = attachment.Content.LongLength, entries = entries.Count, unpackedBytes = entries.Sum(e => e.Content.LongLength),
                    });
                    foreach (var entry in entries)
                    {
                        Consider(entry.Name, entry.Content, $"{attachmentLabel} / {Label(entry.Name)}", inside);
                    }

                    continue;
                }

                Consider(attachment.Name, attachment.Content, attachmentLabel, settings.Accept);
            }

            void Consider(string? fileName, byte[] bytes, string label, IReadOnlyList<UploadType> accept)
            {
                var index = counted++;
                string? reason = index >= options.MaxAttachmentsPerEmail ? "mail.too_many_attachments"
                    : bytes.LongLength > settings.MaxAttachmentBytes ? "upload.too_large"
                    : UploadRules.Check(fileName ?? "", bytes, accept)?.Code;
                if (reason is not null)
                {
                    rejected.Add(new JsonObject { ["name"] = label, ["reason"] = reason });
                    return;
                }

                var type = UploadRules.Match(fileName ?? "", accept)!;
                var name = UploadService.StoredName(fileName ?? "", type.Extension);
                var sha256 = DocumentKeys.Sha256Hex(bytes);
                var row = MailAttachment.Stage(workflowId, runKey, position++, name, type.Extension, type.ContentType, bytes, sha256, now);
                staged.Add(row);
                accepted.Add(new JsonObject
                {
                    ["id"] = row.Id,
                    ["fileName"] = row.FileName,
                    ["contentType"] = row.ContentType,
                    ["size"] = row.Size,
                    ["sha256"] = row.Sha256,
                });
            }
        }

        using var payload = Payload(content, accepted, rejected);
        db.MailAttachments.AddRange(staged);
        var executions = new ExecutionService(db, jobs, _actor, clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            submitted = await executions.SubmitAsync(workflowKey, runKey, runKey[RunKeyPrefix.Length..], new SubmitExecutionRequest(payload.RootElement), ct, startType: NodeCatalog.EmailInbox);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // another Worker started this email's run at the same moment; its run stands
            return false;
        }

        if (!submitted.IsSuccess)
        {
            db.ChangeTracker.Clear();
            throw new MailboxException(submitted.Error!.Code is "workflow.inactive" or "workflow.not_published" ? "mailbox.workflow_unavailable" : "mailbox.run_not_started");
        }

        var executionId = submitted.Value!.Execution.ExecutionId;
        if (!submitted.Value.Created)
        {
            db.ChangeTracker.Clear(); // an earlier poll already started it; the staged rows of this attempt were not saved
            return true;
        }

        foreach (var row in staged)
        {
            row.AttachExecution(executionId);
        }

        Audit(Actions.EmailReceived, ExecutionService.EntityType, executionId,
            new { workflowKey, connection = connectionKey, attachments = staged.Count, rejectedAttachments = rejected.Count });
        await db.SaveChangesAsync(CancellationToken.None);
        return true;
    }

    /// <summary>
    /// <c>{ mail: { from, to, subject, receivedAt, text }, attachments: [ { id, fileName, contentType, size, sha256 } ], rejectedAttachments: [ { name, reason } ] }</c>.
    /// The text is cut so the whole payload stays within the data limit.
    /// </summary>
    internal static JsonDocument Payload(MailContent content, JsonArray accepted, JsonArray rejected)
    {
        ArgumentNullException.ThrowIfNull(content);
        JsonObject Build(string text) => new()
        {
            ["mail"] = new JsonObject
            {
                ["from"] = Cut(content.From, MaxAddress),
                ["to"] = new JsonArray([.. content.To.Take(MaxRecipients).Select(t => (JsonNode)JsonValue.Create(Cut(t, MaxAddress))!)]),
                ["subject"] = Cut(content.Subject, MaxSubject),
                ["receivedAt"] = content.ReceivedAt,
                ["text"] = text,
            },
            ["attachments"] = accepted.DeepClone(),
            ["rejectedAttachments"] = rejected.DeepClone(),
        };

        var full = Build(content.Text).ToJsonString(PayloadJson);
        if (full.Length <= ExecutionService.MaxDataChars)
        {
            return JsonDocument.Parse(full);
        }

        var room = ExecutionService.MaxDataChars - Build("").ToJsonString(PayloadJson).Length - 64;
        var text = content.Text;
        while (text.Length > 0)
        {
            text = text[..Math.Max(0, Math.Min(text.Length - 1, room))];
            var candidate = Build(text).ToJsonString(PayloadJson);
            if (candidate.Length <= ExecutionService.MaxDataChars)
            {
                return JsonDocument.Parse(candidate);
            }

            room -= Math.Max(1, (candidate.Length - ExecutionService.MaxDataChars) * 2); // escaped characters take more room
        }

        return JsonDocument.Parse(Build("").ToJsonString(PayloadJson));
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary><c>mail:</c> and the first 32 hex characters of a SHA-256 of the connection, folder and provider id: stable, and names nothing.</summary>
    public static string RunKey(string connectionKey, string folder, string providerId) =>
        RunKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{connectionKey}\n{folder}\n{providerId}")))[..32];

    /// <summary>Staged attachments no run took within <see cref="MailboxPollingOptions.Retention"/> lose their bytes (the step then fails <c>mail.attachment_expired</c>).</summary>
    private async Task ExpireAttachmentsAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - options.Retention;
        await db.MailAttachments.Where(a => a.Status == UploadStatus.Staged && a.CreatedAt < cutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, UploadStatus.Expired).SetProperty(a => a.Content, (byte[]?)null), ct);
    }

    private void Audit(string action, string entityType, Guid id, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, entityType, id.ToString(), _actor.Id, _actor.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mailbox poll for workflow {WorkflowKey} failed: {Code}")]
    private static partial void LogPollFailed(ILogger logger, string workflowKey, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mailbox poll for workflow {WorkflowKey} stopped on an unexpected {ErrorType}")]
    private static partial void LogPollError(ILogger logger, string workflowKey, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Marking a message processed for workflow {WorkflowKey} failed ({Code}); the next poll tries again")]
    private static partial void LogMarkFailed(ILogger logger, string workflowKey, string code);
}
