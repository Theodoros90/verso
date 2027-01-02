namespace Verso.Domain.Connections;

/// <summary>
/// An Azure Blob Storage connection created in Configuration, Connections (ADR 0098): an Entra application Verso signs in as, and the containers workflows may
/// choose from. Deactivated, never deleted. The client secret is never held in clear: <see cref="SecretProtected"/> is the encrypted text. Verso only
/// reads from Azure Blob Storage. Field rules are enforced by the service.
/// </summary>
public sealed class AzureBlobConnection
{
    private AzureBlobConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string TenantId { get; private set; } = "";
    public string ClientId { get; private set; } = "";
    /// <summary>The storage account's name; Verso builds its address.</summary>
    public string Account { get; private set; } = "";
    /// <summary>The names of the allowed containers, one per line.</summary>
    public string Containers { get; private set; } = "";
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether Azure Blob inputs may read through this connection. Off by default; only an administrator changes it.</summary>
    public bool AllowReading { get; private set; }
    public bool IsActive { get; private set; }
    public string? SecretProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public IReadOnlyList<string> ContainerList => Containers.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public static AzureBlobConnection Create(string key, string name, string tenantId, string clientId, string account, IEnumerable<string> containers, int timeoutSeconds, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        Name = name.Trim(),
        TenantId = tenantId,
        ClientId = clientId,
        Account = account,
        Containers = string.Join('\n', containers),
        TimeoutSeconds = timeoutSeconds,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(string name, string tenantId, string clientId, string account, IEnumerable<string> containers, int timeoutSeconds, string actor, DateTimeOffset now)
    {
        Name = name.Trim();
        TenantId = tenantId;
        ClientId = clientId;
        Account = account;
        Containers = string.Join('\n', containers);
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted client secret, or removes it with null.</summary>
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

public enum AzureBlobConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request to test a saved Azure Blob connection. The Worker signs in and asks each allowed container for a listing of one entry:
/// no file is read. Rows are deleted after 24 hours.
/// </summary>
public sealed class AzureBlobConnectionTest
{
    public const int MaxMessageLength = 500;

    private AzureBlobConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public AzureBlobConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    /// <summary>What was found at each container, as JSON; null before the sign-in succeeded.</summary>
    public string? ContainerResults { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is AzureBlobConnectionTestStatus.Succeeded or AzureBlobConnectionTestStatus.Failed;

    public static AzureBlobConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = AzureBlobConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = AzureBlobConnectionTestStatus.Running;

    public void Succeed(string containerResults, DateTimeOffset now)
    {
        Status = AzureBlobConnectionTestStatus.Succeeded;
        ContainerResults = containerResults;
        CompletedAt = now;
    }

    public void Fail(string code, string message, string? containerResults, DateTimeOffset now)
    {
        Status = AzureBlobConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        ContainerResults = containerResults;
        CompletedAt = now;
    }
}
