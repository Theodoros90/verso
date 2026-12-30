namespace Verso.Domain.Connections;

/// <summary>What an administrator typed for an AI connection (everything but the key, the provider and the secret).</summary>
/// <param name="Address">Self-hosted: the server's OpenAI-compatible root. Azure OpenAI: the resource's host name, such as <c>bank-ai.openai.azure.com</c>. The other cloud providers: the chosen location or AWS region (ADR 0088).</param>
/// <param name="TenantId">Entra: the directory. Google: the Google Cloud project id.</param>
/// <param name="ClientId">Entra: the application. Google: the service account's e-mail address. AWS: the access key id. Custom REST with an API key: the name of its header.</param>
/// <param name="Models">The approved models as JSON: <c>[{ "name", "label", "kind", "largeForms" }]</c>.</param>
/// <param name="RequestTemplate">Custom REST only: the JSON to send, with pieces such as <c>{{prompt}}</c>; <paramref name="AnswerPath"/>: where the answer is in the reply.</param>
public sealed record AiConnectionContent(string Name, string Address, string AuthType, string TenantId, string ClientId, string Models, string ProcessingLocation,
    string RequestTemplate = "", string AnswerPath = "");

/// <summary>What may be sent through an AI connection. <paramref name="WorkflowIds"/>: ids, sorted, separated by commas; used only when <paramref name="AllWorkflows"/> is false.
/// <paramref name="AllowPrompts"/>: those workflows may also use Run AI prompt, which can send any field its author names (ADR 0089).
/// <paramref name="AllowPictures"/>: their Extract fields steps may also send pictures of scanned pages, signatures and photos included (ADR 0090).
/// <paramref name="AllowChecks"/>: those workflows may also use Check data with AI, which usually sends whole records (ADR 0091).
/// <paramref name="AllowTemplateText"/>: template authors may ask it for wording (Write with AI, ADR 0093).</summary>
public sealed record AiConnectionPermissions(bool AllWorkflows, string WorkflowIds, bool AllowMappings, bool AllowAssistant, bool AllowPrompts = false, bool AllowPictures = false, bool AllowChecks = false,
    bool AllowTemplateText = false);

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
    /// <summary><c>self-hosted</c>, <c>ollama</c>, <c>vllm</c>, <c>custom-rest</c>, <c>azure-openai</c>, <c>openai</c>, <c>anthropic</c>, <c>google-gemini</c> or <c>aws-bedrock</c>.</summary>
    public string Provider { get; private set; } = "";
    public string Address { get; private set; } = "";
    /// <summary><c>none</c>, <c>bearer</c>, <c>api-key</c>, <c>entra</c>, <c>service-account</c> or <c>access-key</c>.</summary>
    public string AuthType { get; private set; } = "";
    public string TenantId { get; private set; } = "";
    public string ClientId { get; private set; } = "";
    public string? SecretProtected { get; private set; }
    public string Models { get; private set; } = "[]";
    /// <summary>Where the cloud provider processes data. Azure OpenAI: a note for people, not checked by Verso. The others: from the chosen location and models.</summary>
    public string ProcessingLocation { get; private set; } = "";
    public string RequestTemplate { get; private set; } = "";
    public string AnswerPath { get; private set; } = "";
    public bool AllWorkflows { get; private set; }
    public string WorkflowIds { get; private set; } = "";
    public bool AllowMappings { get; private set; }
    public bool AllowAssistant { get; private set; }
    public bool AllowPrompts { get; private set; }
    public bool AllowPictures { get; private set; }
    public bool AllowChecks { get; private set; }
    public bool AllowTemplateText { get; private set; }
    public bool IsActive { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public AiConnectionContent Content => new(Name, Address, AuthType, TenantId, ClientId, Models, ProcessingLocation, RequestTemplate, AnswerPath);

    public AiConnectionPermissions Permissions => new(AllWorkflows, WorkflowIds, AllowMappings, AllowAssistant, AllowPrompts, AllowPictures, AllowChecks, AllowTemplateText);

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
        (Name, Address, AuthType, TenantId, ClientId, Models, ProcessingLocation, RequestTemplate, AnswerPath) =
            (content.Name, content.Address, content.AuthType, content.TenantId, content.ClientId, content.Models, content.ProcessingLocation, content.RequestTemplate, content.AnswerPath);
        Touch(actor, now);
    }

    public void SetPermissions(AiConnectionPermissions permissions, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        (AllWorkflows, WorkflowIds, AllowMappings, AllowAssistant, AllowPrompts, AllowPictures, AllowChecks, AllowTemplateText) =
            (permissions.AllWorkflows, permissions.WorkflowIds, permissions.AllowMappings, permissions.AllowAssistant, permissions.AllowPrompts, permissions.AllowPictures, permissions.AllowChecks, permissions.AllowTemplateText);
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
