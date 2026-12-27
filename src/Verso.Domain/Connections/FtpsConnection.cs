namespace Verso.Domain.Connections;

/// <summary>
/// An FTPS connection created in Configuration, Connections (ADR 0064): an FTP server reached over TLS that an FTPS folder input reads from and an Upload to FTPS step (ADR 0080) writes to.
/// Deactivated, never deleted. The password is never held in clear: <see cref="PasswordProtected"/> is the encrypted text. Plain FTP does not exist
/// here: <see cref="Encryption"/> is always explicit or implicit TLS. <see cref="CertificateThumbprint"/> optionally pins the server's certificate;
/// without it the certificate must be trusted by the Worker's Windows and name the host. Field rules are enforced by the service.
/// </summary>
public sealed class FtpsConnection
{
    public const string Explicit = "explicit";
    public const string Implicit = "implicit";

    private FtpsConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Host { get; private set; } = "";
    public int Port { get; private set; } = 21;
    public string UserName { get; private set; } = "";
    /// <summary><see cref="Explicit"/> (AUTH TLS) or <see cref="Implicit"/> (TLS from the first byte).</summary>
    public string Encryption { get; private set; } = Explicit;
    /// <summary>64 upper-case hex characters (SHA-256 of the certificate), or empty when not pinned.</summary>
    public string CertificateThumbprint { get; private set; } = "";
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether FTPS folder inputs may read (and move) files on this server. Off by default; only an administrator changes it.</summary>
    public bool AllowReading { get; private set; }
    /// <summary>Whether Upload to FTPS steps may put files on this server (ADR 0080). Off by default; only an administrator changes it.</summary>
    public bool AllowUploads { get; private set; }
    public bool IsActive { get; private set; }
    public string? PasswordProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static FtpsConnection Create(
        string key, string name, string host, int port, string userName, string encryption, string certificateThumbprint, int timeoutSeconds,
        string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        Name = name.Trim(),
        Host = host.Trim(),
        Port = port,
        UserName = userName.Trim(),
        Encryption = encryption,
        CertificateThumbprint = certificateThumbprint,
        TimeoutSeconds = timeoutSeconds,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(string name, string host, int port, string userName, string encryption, string certificateThumbprint, int timeoutSeconds, string actor, DateTimeOffset now)
    {
        Name = name.Trim();
        Host = host.Trim();
        Port = port;
        UserName = userName.Trim();
        Encryption = encryption;
        CertificateThumbprint = certificateThumbprint;
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted password, or removes it with null.</summary>
    public void SetPassword(string? protectedPassword, string actor, DateTimeOffset now)
    {
        PasswordProtected = protectedPassword;
        Touch(actor, now);
    }

    public void SetAllowReading(bool allow, string actor, DateTimeOffset now)
    {
        AllowReading = allow;
        Touch(actor, now);
    }

    public void SetAllowUploads(bool allow, string actor, DateTimeOffset now)
    {
        AllowUploads = allow;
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

public enum FtpsConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request to test a saved FTPS connection. The Worker connects, checks the certificate, signs in and counts the login folder's entries: nothing is
/// written or moved. <see cref="PresentedThumbprint"/> is the SHA-256 of the certificate the server showed (public), so an administrator can pin it.
/// Rows are deleted after 24 hours.
/// </summary>
public sealed class FtpsConnectionTest
{
    public const int MaxMessageLength = 500;

    private FtpsConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public FtpsConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    public string? PresentedThumbprint { get; private set; }
    /// <summary>Whether the presented certificate chains to a root the Worker trusts and names the host (null when no certificate was seen).</summary>
    public bool? CertificateTrusted { get; private set; }
    public int? EntryCount { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is FtpsConnectionTestStatus.Succeeded or FtpsConnectionTestStatus.Failed;

    public static FtpsConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = FtpsConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = FtpsConnectionTestStatus.Running;

    public void Succeed(int? entryCount, string? presentedThumbprint, bool? trusted, DateTimeOffset now)
    {
        Status = FtpsConnectionTestStatus.Succeeded;
        EntryCount = entryCount;
        PresentedThumbprint = presentedThumbprint;
        CertificateTrusted = trusted;
        CompletedAt = now;
    }

    public void Fail(string code, string message, string? presentedThumbprint, bool? trusted, DateTimeOffset now)
    {
        Status = FtpsConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        PresentedThumbprint = presentedThumbprint;
        CertificateTrusted = trusted;
        CompletedAt = now;
    }
}
