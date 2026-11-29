using System.Text.Json;
using Verso.Application.Uploads;
using Verso.Application.Workflows;

namespace Verso.Application.Mailboxes;

/// <summary>A failure of a mailbox operation with one of Verso's own codes (never the provider's text, which can name the mailbox or the login).</summary>
public sealed class MailboxException(string code) : Exception(MailboxProbeMessages.For(code))
{
    public string Code { get; } = code;
}

/// <summary>What a listing returns about one unprocessed message: the provider's id, the sender's plain address and the subject, for the step's filters.</summary>
public sealed record MailSummary(string Id, string From, string Subject);

/// <summary>One attachment as read from the message: its name as sent (never used as a path) and its bytes.</summary>
public sealed record MailFile(string Name, byte[] Content);

/// <summary>A message read in full. <see cref="Text"/> is the plain-text body (HTML converted to text), already length-capped.</summary>
public sealed record MailContent(string From, IReadOnlyList<string> To, string Subject, DateTimeOffset? ReceivedAt, string Text, IReadOnlyList<MailFile> Attachments);

/// <summary>The result of reading one message: its content, or why it can't start a run (<c>mail.too_large</c>, <c>mail.unreadable</c>).</summary>
public sealed record MailFetch(MailContent? Content, string? RejectCode)
{
    public static MailFetch Of(MailContent content) => new(content, null);

    public static MailFetch Rejected(string code) => new(null, code);
}

/// <summary>What happens to a message once its run exists. <see cref="Delete"/> is only allowed for POP3 (ADR 0024).</summary>
public enum MailAfter
{
    Move,
    MarkRead,
    Delete,
}

/// <summary>
/// One signed-in connection to a mailbox folder. Reading never marks a message read; only <see cref="MarkProcessedAsync"/> changes the mailbox,
/// and only in the ways <see cref="MailAfter"/> names. Nothing is ever sent.
/// </summary>
public interface IMailboxSession : IAsyncDisposable
{
    /// <summary>Unprocessed messages, oldest first, at most <paramref name="max"/>. Throws <see cref="MailboxException"/> when the mailbox can't be read.</summary>
    Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct);

    /// <summary>Reads one message in full, refusing one larger than <paramref name="maxBytes"/>. Throws <see cref="MailboxException"/> on a connection problem.</summary>
    Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct);

    /// <summary>Marks a message processed (read, or moved to <paramref name="processedFolder"/>, created when missing; or deleted for POP3).</summary>
    Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct);
}

/// <summary>The Worker's mailbox polling settings (section <c>Mailbox</c>).</summary>
public sealed class MailboxPollingOptions
{
    public const string Section = "Mailbox";

    /// <summary>How often each mailbox is read; never below 30 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Runs started per mailbox per poll; the rest wait for the next poll.</summary>
    public int MaxMessagesPerPoll { get; set; } = 25;

    /// <summary>Messages listed per poll to apply the filters to (non-matching messages are left unread and listed again).</summary>
    public int MaxListedPerPoll { get; set; } = 200;

    public int MaxAttachmentsPerEmail { get; set; } = 10;

    /// <summary>The largest message read; a larger one is rejected without a run.</summary>
    public long MaxMessageBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>How long staged attachment bytes are kept for a run that has not taken them.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long a Worker holds a mailbox it is polling; after that another Worker may poll it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan EffectiveInterval => PollInterval < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : PollInterval;
}

/// <summary>The settings of an Email inbox step (ADR 0024), read from its config. A step without a connection stays simulated.</summary>
public sealed record EmailInboxSettings(
    string Connection, string Folder, bool Attachments, IReadOnlyList<string> Senders, string SubjectContains, IReadOnlyList<UploadType> Accept,
    long MaxAttachmentBytes, bool RequireAttachment, MailAfter After, string ProcessedFolder)
{
    public const string DefaultAccept = "PDF, XML, CSV";
    public const string DefaultProcessedFolder = "Processed";

    /// <summary>Null when the step has no connection (simulated: runs are submitted to the API).</summary>
    public static EmailInboxSettings? Parse(JsonElement config, long ceilingBytes)
    {
        if (config.ValueKind != JsonValueKind.Object || Text(config, "connection") is not { Length: > 0 } connection)
        {
            return null;
        }

        var accept = Text(config, "accept") is { Length: > 0 } a ? a : DefaultAccept;
        var senders = (Text(config, "senders") ?? "")
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .ToList();
        var after = Text(config, "afterProcessing") switch
        {
            "read" => MailAfter.MarkRead,
            "delete" => MailAfter.Delete,
            _ => MailAfter.Move,
        };
        return new EmailInboxSettings(
            connection,
            Text(config, "folder") is { Length: > 0 } f ? f : "Inbox",
            !config.TryGetProperty("attachments", out var att) || att.ValueKind != JsonValueKind.False,
            senders,
            Text(config, "subjectContains") ?? "",
            UploadRules.ParseAccept(accept),
            UploadRules.MaxBytes(Text(config, "maxSize") ?? "", ceilingBytes),
            config.TryGetProperty("requireAttachment", out var req) && req.ValueKind == JsonValueKind.True,
            after,
            Text(config, "processedFolder") is { Length: > 0 } p ? p : DefaultProcessedFolder);
    }

    /// <summary>Whether a message passes the step's sender and subject filters. A sender entry is an address or <c>@domain</c>.</summary>
    public bool Matches(MailSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var from = summary.From.Trim().ToLowerInvariant();
        if (Senders.Count > 0 && !Senders.Any(s => s.StartsWith('@') ? from.EndsWith(s, StringComparison.Ordinal) : from == s))
        {
            return false;
        }

        return SubjectContains.Length == 0 || summary.Subject.Contains(SubjectContains, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Text(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
}

/// <summary>The identity recorded on runs started from a mailbox.</summary>
public sealed class MailboxUser : ICurrentUser
{
    public const string ActorId = "verso.email-inbox";
    public const string ActorName = "Email inbox";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

internal static class EmailInboxNodes
{
    /// <summary>The Email inbox start step of a published definition, or null.</summary>
    public static WorkflowNode? StartStep(string definition) =>
        WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => n.Type == NodeCatalog.EmailInbox);
}
