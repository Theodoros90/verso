namespace Verso.Domain.Connections;

/// <summary>
/// A mailbox connection created in Configuration, Connections (ADR 0024): Microsoft 365, Gmail, IMAP or POP3. Deactivated, never deleted.
/// The secret (client secret, service-account key, password) is never held in clear: <see cref="SecretProtected"/> is the encrypted text.
/// Field rules are enforced by the service. Not every field applies to every provider: Microsoft 365 uses tenant and client id, Gmail only the address
/// and the key, IMAP and POP3 the server, port, security and login.
/// </summary>
public sealed class MailboxConnection
{
    public const string Microsoft365 = "microsoft-365";
    public const string Gmail = "gmail";
    public const string Imap = "imap";
    public const string Pop3 = "pop3";

    private MailboxConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    /// <summary>One of the provider constants. Never changes after creation.</summary>
    public string Provider { get; private set; } = Imap;
    public string Name { get; private set; } = "";
    /// <summary>The address of the mailbox that is read (the user for Graph and Gmail).</summary>
    public string Address { get; private set; } = "";
    /// <summary>IMAP and POP3 only: the host name. Empty otherwise.</summary>
    public string Server { get; private set; } = "";
    /// <summary>IMAP and POP3 only; 0 means the provider's default port.</summary>
    public int Port { get; private set; }
    /// <summary>IMAP and POP3 only: <c>tls</c> (implicit) or <c>starttls</c>. Never plain text.</summary>
    public string Security { get; private set; } = "tls";
    /// <summary>IMAP and POP3 only: the login. Empty otherwise.</summary>
    public string UserName { get; private set; } = "";
    /// <summary>Microsoft 365 only: the directory (tenant) id.</summary>
    public string TenantId { get; private set; } = "";
    /// <summary>Microsoft 365 only: the application (client) id.</summary>
    public string ClientId { get; private set; } = "";
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether an Email inbox workflow step may read this mailbox. Off by default; only an administrator changes it.</summary>
    public bool AllowReading { get; private set; }
    public bool IsActive { get; private set; }
    public string? SecretProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static MailboxConnection Create(
        string key, string provider, string name, string address, string server, int port, string security, string userName, string tenantId,
        string clientId, int timeoutSeconds, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        Provider = provider,
        Name = name.Trim(),
        Address = address.Trim(),
        Server = server.Trim(),
        Port = port,
        Security = security,
        UserName = userName.Trim(),
        TenantId = tenantId.Trim(),
        ClientId = clientId.Trim(),
        TimeoutSeconds = timeoutSeconds,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(
        string name, string address, string server, int port, string security, string userName, string tenantId, string clientId,
        int timeoutSeconds, string actor, DateTimeOffset now)
    {
        Name = name.Trim();
        Address = address.Trim();
        Server = server.Trim();
        Port = port;
        Security = security;
        UserName = userName.Trim();
        TenantId = tenantId.Trim();
        ClientId = clientId.Trim();
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted secret, or removes it with null.</summary>
    public void SetSecret(string? protectedSecret, string actor, DateTimeOffset now)
    {
        SecretProtected = protectedSecret;
        Touch(actor, now);
    }

    public void SetAllowReading(bool allow, string actor, DateTimeOffset now)
    {
        AllowReading = allow;
        Touch(actor, now);
    }

    public void Deactivate(string actor, DateTimeOffset now)
    {
        IsActive = false;
        Touch(actor, now);
    }

    public void Activate(string actor, DateTimeOffset now)
    {
        IsActive = true;
        Touch(actor, now);
    }

    private void Touch(string actor, DateTimeOffset now)
    {
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}

public enum MailboxConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>A request to test a saved mailbox connection. The Worker signs in and lists the folders only: no message is read or changed. Rows are deleted after 24 hours.</summary>
public sealed class MailboxConnectionTest
{
    public const int MaxMessageLength = 500;

    private MailboxConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public MailboxConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    /// <summary>How many folders (labels) the listing returned, when the test succeeded.</summary>
    public int? FolderCount { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is MailboxConnectionTestStatus.Succeeded or MailboxConnectionTestStatus.Failed;

    public static MailboxConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = MailboxConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = MailboxConnectionTestStatus.Running;

    public void Succeed(int? folderCount, DateTimeOffset now)
    {
        Status = MailboxConnectionTestStatus.Succeeded;
        FolderCount = folderCount;
        CompletedAt = now;
    }

    public void Fail(string code, string message, DateTimeOffset now)
    {
        Status = MailboxConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        CompletedAt = now;
    }
}
