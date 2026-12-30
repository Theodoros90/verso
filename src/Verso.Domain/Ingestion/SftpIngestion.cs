namespace Verso.Domain.Ingestion;

/// <summary>
/// The poll state of one SFTP folder input with an SFTP connection (ADR 0044). A Worker takes a poll by a conditional
/// update of <see cref="LockedUntil"/> (only one Worker polls a step at a time). <see cref="FailingSince"/> is set while polls fail, so
/// <c>SftpPollFailed</c> is audited once per outage. Never holds a host, a login, a file name or a secret.
/// </summary>
public sealed class SftpWatch
{
    private SftpWatch() { } // EF Core

    public Guid WorkflowId { get; private set; }
    /// <summary>The input step this state belongs to: a workflow may have several of one kind (ADR 0095).</summary>
    public string NodeId { get; private set; } = "";
    public string WorkflowKey { get; private set; } = "";
    public string ConnectionKey { get; private set; } = "";
    public DateTimeOffset? LastPollAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    /// <summary>Null after a successful poll; the code of the last failure otherwise (for example <c>sftp.login_failed</c>).</summary>
    public string? LastCode { get; private set; }
    public DateTimeOffset? FailingSince { get; private set; }
    public int LastStarted { get; private set; }

    public static SftpWatch Start(Guid workflowId, string nodeId, string workflowKey, string connectionKey) =>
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
