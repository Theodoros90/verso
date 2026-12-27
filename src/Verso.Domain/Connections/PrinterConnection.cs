namespace Verso.Domain.Connections;

/// <summary>
/// A printer (or print server queue) reached over IPP with TLS, created in Configuration, Connections (ADR 0084). Deactivated, never deleted. The password is
/// never held in clear: <see cref="PasswordProtected"/> is the encrypted text. <see cref="CertificateThumbprint"/> optionally pins the printer's certificate;
/// without it the certificate must be trusted by the Worker's Windows and name the host. Field rules are enforced by the service.
/// </summary>
public sealed class PrinterConnection
{
    public const string AuthNone = "none";
    public const string AuthBasic = "basic";
    public const int MaxCapabilitiesLength = 8000;

    private PrinterConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Host { get; private set; } = "";
    public int Port { get; private set; } = 631;
    /// <summary>The printer's path, such as <c>/ipp/print</c>.</summary>
    public string Path { get; private set; } = "";
    /// <summary>64 upper-case hex characters (SHA-256 of the certificate), or empty when not pinned.</summary>
    public string CertificateThumbprint { get; private set; } = "";
    public string AuthType { get; private set; } = AuthNone;
    public string UserName { get; private set; } = "";
    public string? PasswordProtected { get; private set; }
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether Print document steps may print here. Off by default; only an administrator changes it.</summary>
    public bool AllowPrinting { get; private set; }
    public bool IsActive { get; private set; }
    /// <summary>What the printer offered at the last successful test (JSON), written by the Worker; null before one, or after the address changed.</summary>
    public string? Capabilities { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static PrinterConnection Create(string key, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(string name, string host, int port, string path, string certificateThumbprint, string authType, string userName, int timeoutSeconds, string actor, DateTimeOffset now)
    {
        if (Host != host || Port != port || Path != path)
        {
            Capabilities = null; // another printer: what the old one offered says nothing about it
        }

        Name = name;
        Host = host;
        Port = port;
        Path = path;
        CertificateThumbprint = certificateThumbprint;
        AuthType = authType;
        UserName = userName;
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted password, or removes it with null.</summary>
    public void SetPassword(string? protectedPassword, string actor, DateTimeOffset now)
    {
        PasswordProtected = protectedPassword;
        Touch(actor, now);
    }

    public void SetAllowPrinting(bool allow, string actor, DateTimeOffset now)
    {
        AllowPrinting = allow;
        Touch(actor, now);
    }

    public void SetActive(bool active, string actor, DateTimeOffset now)
    {
        IsActive = active;
        Touch(actor, now);
    }

    private void Touch(string actor, DateTimeOffset now)
    {
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}

public enum PrinterConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request to test a saved printer connection. The Worker asks the printer for its attributes: nothing is printed. <see cref="PresentedThumbprint"/> is the
/// SHA-256 of the certificate the printer showed (public), so an administrator can pin it. Rows are deleted after 24 hours.
/// </summary>
public sealed class PrinterConnectionTest
{
    public const int MaxMessageLength = 500;

    private PrinterConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public PrinterConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    public string? PresentedThumbprint { get; private set; }
    /// <summary>Whether the presented certificate chains to a root the Worker trusts and names the host (null when no certificate was seen).</summary>
    public bool? CertificateTrusted { get; private set; }
    /// <summary>What the printer offers (JSON), when it answered.</summary>
    public string? Capabilities { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is PrinterConnectionTestStatus.Succeeded or PrinterConnectionTestStatus.Failed;

    public static PrinterConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = PrinterConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = PrinterConnectionTestStatus.Running;

    public void Succeed(string capabilities, string? presentedThumbprint, bool? trusted, DateTimeOffset now)
    {
        Status = PrinterConnectionTestStatus.Succeeded;
        Finish(capabilities, presentedThumbprint, trusted, now);
    }

    public void Fail(string code, string message, string? capabilities, string? presentedThumbprint, bool? trusted, DateTimeOffset now)
    {
        Status = PrinterConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        Finish(capabilities, presentedThumbprint, trusted, now);
    }

    private void Finish(string? capabilities, string? presentedThumbprint, bool? trusted, DateTimeOffset now)
    {
        Capabilities = capabilities;
        PresentedThumbprint = presentedThumbprint;
        CertificateTrusted = trusted;
        CompletedAt = now;
    }
}
