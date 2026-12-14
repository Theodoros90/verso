namespace Verso.Domain.Connections;

/// <summary>
/// An e-signature connection created in Configuration, Connections (ADR 0042): a DocuSign account the Request e-signature step sends envelopes from.
/// Deactivated, never deleted. The RSA private key of the DocuSign app is never held in clear: <see cref="PrivateKeyProtected"/> is the encrypted text.
/// Field rules are enforced by the service.
/// </summary>
public sealed class SignatureConnection
{
    public const string Demo = "demo";
    public const string Production = "production";

    private SignatureConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    /// <summary><see cref="Demo"/> or <see cref="Production"/>: fixes the sign-in host.</summary>
    public string Environment { get; private set; } = Demo;
    public Guid IntegrationKey { get; private set; }
    public Guid UserId { get; private set; }
    public Guid AccountId { get; private set; }
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether Request e-signature steps may send envelopes through this connection. Off by default; only an administrator changes it.</summary>
    public bool AllowSending { get; private set; }
    public bool IsActive { get; private set; }
    public string? PrivateKeyProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static SignatureConnection Create(
        string key, string name, string environment, Guid integrationKey, Guid userId, Guid accountId, int timeoutSeconds, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        Name = name.Trim(),
        Environment = environment,
        IntegrationKey = integrationKey,
        UserId = userId,
        AccountId = accountId,
        TimeoutSeconds = timeoutSeconds,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(string name, string environment, Guid integrationKey, Guid userId, Guid accountId, int timeoutSeconds, string actor, DateTimeOffset now)
    {
        Name = name.Trim();
        Environment = environment;
        IntegrationKey = integrationKey;
        UserId = userId;
        AccountId = accountId;
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted private key, or removes it with null.</summary>
    public void SetPrivateKey(string? protectedKey, string actor, DateTimeOffset now)
    {
        PrivateKeyProtected = protectedKey;
        Touch(actor, now);
    }

    public void SetAllowSending(bool allow, string actor, DateTimeOffset now)
    {
        AllowSending = allow;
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

public enum SignatureConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request to test a saved e-signature connection. The Worker signs in (JWT grant) and reads the user's accounts: nothing is sent.
/// <see cref="AccountName"/> is the DocuSign account's name, shown to the administrator. Rows are deleted after 24 hours.
/// </summary>
public sealed class SignatureConnectionTest
{
    public const int MaxMessageLength = 500;
    public const int MaxAccountNameLength = 100;

    private SignatureConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public SignatureConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    public string? AccountName { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is SignatureConnectionTestStatus.Succeeded or SignatureConnectionTestStatus.Failed;

    public static SignatureConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = SignatureConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = SignatureConnectionTestStatus.Running;

    public void Succeed(string? accountName, DateTimeOffset now)
    {
        Status = SignatureConnectionTestStatus.Succeeded;
        AccountName = accountName is { Length: > MaxAccountNameLength } ? accountName[..MaxAccountNameLength] : accountName;
        CompletedAt = now;
    }

    public void Fail(string code, string message, DateTimeOffset now)
    {
        Status = SignatureConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        CompletedAt = now;
    }
}
