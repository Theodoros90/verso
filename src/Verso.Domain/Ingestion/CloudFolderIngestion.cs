namespace Verso.Domain.Ingestion;

/// <summary>
/// The poll state of one input that watches a folder in cloud storage (ADR 0098, ADR 0099), taken by a conditional update of <see cref="LockedUntil"/>.
/// Never holds a container, a file name or a secret. Each service has its own table; this base class has none.
/// </summary>
public abstract class CloudFolderWatch
{
    public Guid WorkflowId { get; private set; }
    public string NodeId { get; private set; } = "";
    public string WorkflowKey { get; private set; } = "";
    public string ConnectionKey { get; private set; } = "";
    /// <summary>
    /// A fingerprint of the folder (where it is and whether its sub-folders are read) whose existing files were dealt with; null before the first successful
    /// check. A step pointed at another folder deals with that folder's existing files anew.
    /// </summary>
    public string? SourceKey { get; private set; }
    public DateTimeOffset? LastPollAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    /// <summary>The service asked Verso to wait until then; null otherwise.</summary>
    public DateTimeOffset? NotBefore { get; private set; }
    /// <summary>Null after a successful poll; the code of the last failure otherwise (for example <c>azureblob.login_failed</c>).</summary>
    public string? LastCode { get; private set; }
    public DateTimeOffset? FailingSince { get; private set; }
    public int LastStarted { get; private set; }

    protected static T Begin<T>(T watch, Guid workflowId, string nodeId, string workflowKey, string connectionKey)
        where T : CloudFolderWatch
    {
        ArgumentNullException.ThrowIfNull(watch);
        watch.WorkflowId = workflowId;
        watch.NodeId = nodeId;
        watch.WorkflowKey = workflowKey;
        watch.ConnectionKey = connectionKey;
        return watch;
    }

    public void Follow(string sourceKey) => SourceKey = sourceKey;

    public void Succeed(string connectionKey, int started, DateTimeOffset now)
    {
        ConnectionKey = connectionKey;
        LastPollAt = now;
        LockedUntil = null;
        NotBefore = null;
        LastCode = null;
        FailingSince = null;
        LastStarted = started;
    }

    /// <summary>Records a failed poll. Returns true when this starts an outage (the first failure after a success).</summary>
    public bool Fail(string connectionKey, string code, int started, DateTimeOffset? notBefore, DateTimeOffset now)
    {
        var first = FailingSince is null;
        ConnectionKey = connectionKey;
        LastPollAt = now;
        LockedUntil = null;
        NotBefore = notBefore;
        LastCode = code.Length > 64 ? code[..64] : code;
        FailingSince ??= now;
        LastStarted = started;
        return first;
    }
}

/// <summary>What such an input did about a file.</summary>
public enum CloudFileState
{
    /// <summary>It was there when the step first looked; no run.</summary>
    Existing,
    Started,
    Refused,
    /// <summary>It could not be read, for example because this one file is not allowed. It is tried again, after the files not tried yet.</summary>
    Unread,
}

/// <summary>
/// One file such an input has dealt with. Files stay where they are, so this row, saved together with the run, is what keeps a file from starting a second
/// one. Fingerprints only: never a name, an account or a container.
/// </summary>
public abstract class CloudFileItem
{
    public Guid WorkflowId { get; private set; }
    public string NodeId { get; private set; } = "";
    /// <summary>SHA-256 (lowercase hex) of where the file is and its whole name.</summary>
    public string ItemKey { get; private set; } = "";
    /// <summary>SHA-256 (lowercase hex) of the content's version mark; changes when the content does.</summary>
    public string Version { get; private set; } = "";
    public CloudFileState State { get; private set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    protected static T Fill<T>(T item, Guid workflowId, string nodeId, string itemKey, string version, CloudFileState state, DateTimeOffset now)
        where T : CloudFileItem
    {
        ArgumentNullException.ThrowIfNull(item);
        item.WorkflowId = workflowId;
        item.NodeId = nodeId;
        item.ItemKey = itemKey;
        item.Version = version;
        item.State = state;
        item.FirstSeenAt = now;
        item.UpdatedAt = now;
        return item;
    }

    public void Advance(string version, CloudFileState state, DateTimeOffset now)
    {
        Version = version;
        State = state;
        UpdatedAt = now;
    }
}
