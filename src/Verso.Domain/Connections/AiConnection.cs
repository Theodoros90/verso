namespace Verso.Domain.Connections;

/// <summary>What an administrator typed for an AI connection (everything but the key, the provider and the secret).</summary>
/// <param name="Address">Self-hosted: the server's OpenAI-compatible root. Azure OpenAI: the resource's host name, such as <c>bank-ai.openai.azure.com</c>.</param>
/// <param name="Models">The approved models as JSON: <c>[{ "name", "label", "kind" }]</c>.</param>
public sealed record AiConnectionContent(string Name, string Address, string AuthType, string TenantId, string ClientId, string Models, string ProcessingLocation);

/// <summary>What may be sent through an AI connection. <paramref name="WorkflowIds"/>: ids, sorted, separated by commas; used only when <paramref name="AllWorkflows"/> is false.</summary>
public sealed record AiConnectionPermissions(bool AllWorkflows, string WorkflowIds, bool AllowMappings, bool AllowAssistant);

/// <summary>
/// A model server or cloud AI provider kept in Configuration, Connections (ADR 0087). The provider never changes and the key is never shared with an API
/// connection, so a published workflow can't move from the bank's server to the cloud unnoticed. Deactivated, never deleted. The secret is only held encrypted.
/// </summary>
public sealed class AiConnection
{
    private AiConnection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    /// <summary><c>self-hosted</c> or <c>azure-openai</c>.</summary>
    public string Provider { get; private set; } = "";
    public string Address { get; private set; } = "";
    /// <summary><c>none</c>, <c>bearer</c>, <c>api-key</c> or <c>entra</c>.</summary>
    public string AuthType { get; private set; } = "";
    public string TenantId { get; private set; } = "";
    public string ClientId { get; private set; } = "";
    public string? SecretProtected { get; private set; }
    public string Models { get; private set; } = "[]";
    /// <summary>Where the bank's cloud deployment processes data: a note for people, not checked by Verso.</summary>
    public string ProcessingLocation { get; private set; } = "";
    public bool AllWorkflows { get; private set; }
    public string WorkflowIds { get; private set; } = "";
    public bool AllowMappings { get; private set; }
    public bool AllowAssistant { get; private set; }
    public bool IsActive { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public AiConnectionContent Content => new(Name, Address, AuthType, TenantId, ClientId, Models, ProcessingLocation);

    public AiConnectionPermissions Permissions => new(AllWorkflows, WorkflowIds, AllowMappings, AllowAssistant);

    public static AiConnection Create(string key, string provider, AiConnectionContent content, AiConnectionPermissions permissions, string actor, DateTimeOffset now)
    {
        var connection = new AiConnection { Id = Guid.CreateVersion7(now), Key = key, Provider = provider, IsActive = true, CreatedAt = now, CreatedBy = actor };
        connection.Update(content, actor, now);
        connection.SetPermissions(permissions, actor, now);
        return connection;
    }

    public void Update(AiConnectionContent content, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        (Name, Address, AuthType, TenantId, ClientId, Models, ProcessingLocation) =
            (content.Name, content.Address, content.AuthType, content.TenantId, content.ClientId, content.Models, content.ProcessingLocation);
        Touch(actor, now);
    }

    public void SetPermissions(AiConnectionPermissions permissions, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        (AllWorkflows, WorkflowIds, AllowMappings, AllowAssistant) = (permissions.AllWorkflows, permissions.WorkflowIds, permissions.AllowMappings, permissions.AllowAssistant);
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted secret, or removes it with null.</summary>
    public void SetSecret(string? protectedSecret, string actor, DateTimeOffset now)
    {
        SecretProtected = protectedSecret;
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

public enum AiConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>A request to test one model of an AI connection: the Worker sends made-up text only. Rows are deleted after 24 hours.</summary>
public sealed class AiConnectionTest
{
    public const int MaxMessageLength = 500;

    private AiConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public string Model { get; private set; } = "";
    public AiConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    public int? ElapsedMs { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is AiConnectionTestStatus.Succeeded or AiConnectionTestStatus.Failed;

    public static AiConnectionTest Create(Guid connectionId, string connectionKey, string model, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Model = model,
        Status = AiConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = AiConnectionTestStatus.Running;

    public void Succeed(int elapsedMs, DateTimeOffset now)
    {
        Status = AiConnectionTestStatus.Succeeded;
        ElapsedMs = elapsedMs;
        CompletedAt = now;
    }

    public void Fail(string code, string message, int? elapsedMs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(message);
        Status = AiConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        ElapsedMs = elapsedMs;
        CompletedAt = now;
    }
}
