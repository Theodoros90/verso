namespace Verso.Domain.Ingestion;

/// <summary>
/// One attachment of an email that started a run of an Email inbox step (ADR 0024). Staged by the Worker's mailbox poll together with the run
/// (same save), copied into the document store by the step and then marked Taken (bytes dropped). <see cref="RunKey"/> is the run's
/// idempotency key, so the step only takes attachments of its own email. The status values are those of <see cref="UploadStatus"/>.
/// </summary>
public sealed class MailAttachment
{
    public const int MaxFileNameLength = 200;
    public const int MaxRunKeyLength = 100;

    private MailAttachment() { } // EF Core

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }
    public string RunKey { get; private set; } = "";
    /// <summary>The position of the attachment in the run's <c>attachments</c> list (0-based).</summary>
    public int Position { get; private set; }
    /// <summary>Sanitised (no path, at most 200 characters), always ending in <see cref="Extension"/>.</summary>
    public string FileName { get; private set; } = "";
    public string Extension { get; private set; } = "";
    public string ContentType { get; private set; } = "";
    public long Size { get; private set; }
    public string Sha256 { get; private set; } = "";
    public byte[]? Content { get; private set; }
    public UploadStatus Status { get; private set; }
    public Guid? ExecutionId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static MailAttachment Stage(
        Guid workflowId, string runKey, int position, string fileName, string extension, string contentType, byte[] content, string sha256, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(runKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.Length > MaxFileNameLength || runKey.Length > MaxRunKeyLength)
        {
            throw new ArgumentException("File name or run key too long.");
        }

        return new MailAttachment
        {
            Id = Guid.CreateVersion7(now),
            WorkflowId = workflowId,
            RunKey = runKey,
            Position = position,
            FileName = fileName,
            Extension = extension,
            ContentType = contentType,
            Size = content.LongLength,
            Sha256 = sha256,
            Content = content,
            Status = UploadStatus.Staged,
            CreatedAt = now,
        };
    }

    public void AttachExecution(Guid executionId) => ExecutionId = executionId;

    /// <summary>The step copied the attachment into the store. The bytes are dropped; calling it again changes nothing.</summary>
    public void MarkTaken()
    {
        Status = UploadStatus.Taken;
        Content = null;
    }
}

/// <summary>
/// The poll state of one Email inbox step with a mailbox connection (ADR 0024). A Worker takes a poll by a
/// conditional update of <see cref="LockedUntil"/> (only one Worker polls a step at a time). <see cref="FailingSince"/> is set
/// while polls fail, so <c>MailboxPollFailed</c> is audited once per outage, not on every poll. Never holds an address, a subject or a secret.
/// </summary>
public sealed class MailboxWatch
{
    private MailboxWatch() { } // EF Core

    public Guid WorkflowId { get; private set; }
    /// <summary>The input step this state belongs to: a workflow may have several of one kind (ADR 0095).</summary>
    public string NodeId { get; private set; } = "";
    public string WorkflowKey { get; private set; } = "";
    public string ConnectionKey { get; private set; } = "";
    public DateTimeOffset? LastPollAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    /// <summary>Null after a successful poll; the code of the last failure otherwise (for example <c>mailbox.login_failed</c>).</summary>
    public string? LastCode { get; private set; }
    public DateTimeOffset? FailingSince { get; private set; }
    public int LastStarted { get; private set; }

    public static MailboxWatch Start(Guid workflowId, string nodeId, string workflowKey, string connectionKey) =>
        new() { WorkflowId = workflowId, NodeId = nodeId, WorkflowKey = workflowKey, ConnectionKey = connectionKey };

    /// <summary>Records a successful poll. Returns true when this ends an outage.</summary>
    public bool Succeed(string connectionKey, int started, DateTimeOffset now)
    {
        var recovered = FailingSince is not null;
        ConnectionKey = connectionKey;
        LastPollAt = now;
        LockedUntil = null;
        LastCode = null;
        FailingSince = null;
        LastStarted = started;
        return recovered;
    }

    /// <summary>Records a failed poll. Returns true when this starts an outage (the first failure after a success).</summary>
    public bool Fail(string connectionKey, string code, DateTimeOffset now)
    {
        var first = FailingSince is null;
        ConnectionKey = connectionKey;
        LastPollAt = now;
        LockedUntil = null;
        LastCode = code.Length > 64 ? code[..64] : code;
        FailingSince ??= now;
        LastStarted = 0;
        return first;
    }
}
