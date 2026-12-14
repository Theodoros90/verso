namespace Verso.Domain.Connections;

/// <summary>
/// An SFTP connection created in Configuration, Connections (ADR 0040): the server a Upload to SFTP step writes to. Deactivated, never deleted.
/// The password or private key is never held in clear: <see cref="SecretProtected"/> (and <see cref="PassphraseProtected"/> for an encrypted key) is the
/// encrypted text. <see cref="HostKeyFingerprint"/> pins the server's identity; a connection without one can be tested but never uploads.
/// Field rules are enforced by the service.
/// </summary>
public sealed class SftpConnection
{
    public const string Password = "password";
    public const string PrivateKey = "private-key";

    private SftpConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Host { get; private set; } = "";
    public int Port { get; private set; } = 22;
    public string UserName { get; private set; } = "";
    /// <summary><see cref="Password"/> or <see cref="PrivateKey"/>. Never changes after creation.</summary>
    public string AuthMethod { get; private set; } = Password;
    /// <summary><c>SHA256:</c> and 43 base64 characters, or empty when not pinned yet.</summary>
    public string HostKeyFingerprint { get; private set; } = "";
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether Upload to SFTP steps may write to this server. Off by default; only an administrator changes it.</summary>
    public bool AllowUploads { get; private set; }
    /// <summary>Whether SFTP folder inputs may read (and move) files on this server (ADR 0044). Off by default; only an administrator changes it.</summary>
    public bool AllowReading { get; private set; }
    public bool IsActive { get; private set; }
    public string? SecretProtected { get; private set; }
    public string? PassphraseProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static SftpConnection Create(
        string key, string name, string host, int port, string userName, string authMethod, string hostKeyFingerprint, int timeoutSeconds,
        string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        Name = name.Trim(),
        Host = host.Trim(),
        Port = port,
        UserName = userName.Trim(),
        AuthMethod = authMethod,
        HostKeyFingerprint = hostKeyFingerprint,
        TimeoutSeconds = timeoutSeconds,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(string name, string host, int port, string userName, string hostKeyFingerprint, int timeoutSeconds, string actor, DateTimeOffset now)
    {
        Name = name.Trim();
        Host = host.Trim();
        Port = port;
        UserName = userName.Trim();
        HostKeyFingerprint = hostKeyFingerprint;
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted password or private key, or removes it with null.</summary>
    public void SetSecret(string? protectedSecret, string actor, DateTimeOffset now)
    {
        SecretProtected = protectedSecret;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted passphrase of the private key, or removes it with null.</summary>
    public void SetPassphrase(string? protectedPassphrase, string actor, DateTimeOffset now)
    {
        PassphraseProtected = protectedPassphrase;
        Touch(actor, now);
    }

    public void SetAllowUploads(bool allow, string actor, DateTimeOffset now)
    {
        AllowUploads = allow;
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

public enum SftpConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request to test a saved SFTP connection. The Worker connects, checks the host key, signs in and counts the root folder's entries: nothing is
/// written. <see cref="PresentedFingerprint"/> is the host key the server showed (public), so an administrator can pin it. Rows are deleted after 24 hours.
/// </summary>
public sealed class SftpConnectionTest
{
    public const int MaxMessageLength = 500;

    private SftpConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public SftpConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    public string? PresentedFingerprint { get; private set; }
    /// <summary>How many entries the root folder listing returned, when the test succeeded.</summary>
    public int? EntryCount { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is SftpConnectionTestStatus.Succeeded or SftpConnectionTestStatus.Failed;

    public static SftpConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = SftpConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = SftpConnectionTestStatus.Running;

    public void Succeed(int? entryCount, string? presentedFingerprint, DateTimeOffset now)
    {
        Status = SftpConnectionTestStatus.Succeeded;
        EntryCount = entryCount;
        PresentedFingerprint = presentedFingerprint;
        CompletedAt = now;
    }

    public void Fail(string code, string message, string? presentedFingerprint, DateTimeOffset now)
    {
        Status = SftpConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        PresentedFingerprint = presentedFingerprint;
        CompletedAt = now;
    }
}
