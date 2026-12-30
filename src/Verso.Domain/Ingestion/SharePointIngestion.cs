namespace Verso.Domain.Ingestion;

/// <summary>
/// The poll state of one SharePoint folder input of a workflow (ADR 0097), taken by a conditional update of <see cref="LockedUntil"/>.
/// Never holds a site, a file name or a secret.
/// </summary>
public sealed class SharePointWatch
{
    private SharePointWatch() { } // EF Core

    public Guid WorkflowId { get; private set; }
    public string NodeId { get; private set; } = "";
    public string WorkflowKey { get; private set; } = "";
    public string ConnectionKey { get; private set; } = "";
    /// <summary>
    /// A fingerprint of the folder whose existing files were dealt with (site, library and folder); null before the first successful check. A step
    /// pointed at another folder deals with that folder's existing files anew.
    /// </summary>
    public string? SourceKey { get; private set; }
    public DateTimeOffset? LastPollAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    /// <summary>SharePoint asked Verso to wait until then (Retry-After); null otherwise.</summary>
    public DateTimeOffset? NotBefore { get; private set; }
    /// <summary>Null after a successful poll; the code of the last failure otherwise (for example <c>sharepoint.login_failed</c>).</summary>
    public string? LastCode { get; private set; }
    public DateTimeOffset? FailingSince { get; private set; }
    public int LastStarted { get; private set; }

    public static SharePointWatch Start(Guid workflowId, string nodeId, string workflowKey, string connectionKey) =>
        new() { WorkflowId = workflowId, NodeId = nodeId, WorkflowKey = workflowKey, ConnectionKey = connectionKey };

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

/// <summary>What a SharePoint folder input did about a file.</summary>
public enum SharePointItemState
{
    /// <summary>It was there when the step first looked; no run.</summary>
    Existing,
    Started,
    Refused,
}

/// <summary>
/// One file a SharePoint folder input has dealt with (ADR 0097). Files stay in SharePoint, so this row, saved together with the run, is what keeps a file
/// from starting a second one. Fingerprints only: never a name, a site or an id of SharePoint.
/// </summary>
public sealed class SharePointItem
{
    private SharePointItem() { } // EF Core

    public Guid WorkflowId { get; private set; }
    public string NodeId { get; private set; } = "";
    /// <summary>SHA-256 (lowercase hex) of the library's and the file's id.</summary>
    public string ItemKey { get; private set; } = "";
    /// <summary>SHA-256 (lowercase hex) of the content's version mark; changes when the content does.</summary>
    public string Version { get; private set; } = "";
    public SharePointItemState State { get; private set; }
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static SharePointItem Record(Guid workflowId, string nodeId, string itemKey, string version, SharePointItemState state, DateTimeOffset now) => new()
    {
        WorkflowId = workflowId,
        NodeId = nodeId,
        ItemKey = itemKey,
        Version = version,
        State = state,
        FirstSeenAt = now,
        UpdatedAt = now,
    };

    public void Advance(string version, SharePointItemState state, DateTimeOffset now)
    {
        Version = version;
        State = state;
        UpdatedAt = now;
    }
}
