namespace Verso.Domain.Connections;

/// <summary>What an administrator typed for a webhook; compared as a whole to see whether a save changes anything.</summary>
/// <param name="Events">The events it sends, sorted, separated by commas.</param>
/// <param name="WorkflowIds">The chosen workflows' ids, sorted, separated by commas; empty means every workflow.</param>
public sealed record WebhookContent(string Name, string Connection, string Path, string Events, string WorkflowIds);

/// <summary>
/// A webhook kept in Configuration (ADR 0083): which events of which workflows are sent, and through which API connection. Switched off, never deleted.
/// The signing secret is never held in clear. The lines under "Worker" are written only by the Worker.
/// </summary>
public sealed class Webhook
{
    /// <summary>How long the replaced secret still signs, so the receiver can change over.</summary>
    public static readonly TimeSpan PreviousSecretLifetime = TimeSpan.FromHours(24);

    private Webhook() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Connection { get; private set; } = "";
    public string Path { get; private set; } = "";
    public string Events { get; private set; } = "";
    public string WorkflowIds { get; private set; } = "";
    public string SecretProtected { get; private set; } = "";
    public string? PreviousSecretProtected { get; private set; }
    public DateTimeOffset? PreviousSecretUntil { get; private set; }
    public bool IsActive { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    // Worker: sending state.
    public int FailuresInRow { get; private set; }
    public string? LastCode { get; private set; }
    public DateTimeOffset? LastDeliveredAt { get; private set; }
    /// <summary>After many failures in a row: nothing is sent before then.</summary>
    public DateTimeOffset? PausedUntil { get; private set; }
    /// <summary>The Worker pass that is sending this webhook's messages, until <see cref="LockedUntil"/>.</summary>
    public Guid? LockId { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }

    public WebhookContent Content => new(Name, Connection, Path, Events, WorkflowIds);

    public static Webhook Create(string key, WebhookContent content, string secretProtected, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        var webhook = new Webhook { Id = Guid.CreateVersion7(now), Key = key, SecretProtected = secretProtected, IsActive = true, CreatedAt = now, CreatedBy = actor };
        webhook.Update(content, actor, now);
        return webhook;
    }

    public void Update(WebhookContent content, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        (Name, Connection, Path, Events, WorkflowIds) = (content.Name, content.Connection, content.Path, content.Events, content.WorkflowIds);
        Touch(actor, now);
    }

    /// <summary>The current secret keeps signing next to the new one for <see cref="PreviousSecretLifetime"/>.</summary>
    public void ReplaceSecret(string secretProtected, string actor, DateTimeOffset now)
    {
        PreviousSecretProtected = SecretProtected;
        PreviousSecretUntil = now + PreviousSecretLifetime;
        SecretProtected = secretProtected;
        Touch(actor, now);
    }

    /// <summary>False when there was no previous secret still in use.</summary>
    public bool EndPreviousSecret(string actor, DateTimeOffset now)
    {
        var inUse = PreviousSecretProtected is not null && PreviousSecretUntil > now;
        if (PreviousSecretProtected is not null)
        {
            PreviousSecretProtected = null;
            PreviousSecretUntil = null;
            Touch(actor, now);
        }

        return inUse;
    }

    /// <summary>False when nothing changed.</summary>
    public bool SetActive(bool active, string actor, DateTimeOffset now)
    {
        if (IsActive == active)
        {
            return false;
        }

        IsActive = active;
        Touch(actor, now);
        return true;
    }

    private void Touch(string actor, DateTimeOffset now)
    {
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}

public enum WebhookDeliveryState
{
    /// <summary>Waiting for its first or next attempt.</summary>
    Pending,

    /// <summary>The receiver answered 2xx.</summary>
    Delivered,

    /// <summary>The attempts are used up, or it got too old.</summary>
    GivenUp,
}

/// <summary>
/// One message for one webhook (ADR 0083). Written in the same save that ends the run (or parks it at a person), so no event is lost. <see cref="Body"/> is
/// the exact text sent, the same on every attempt; it never holds run data.
/// </summary>
public sealed class WebhookDelivery
{
    /// <summary>The wait before each further attempt: 8 attempts over about 45 hours.</summary>
    private static readonly TimeSpan[] Waits =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromHours(24),
    ];

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(72);
    public const string ExpiredCode = "webhook.expired";
    public const string TestEvent = "webhook.test";

    private WebhookDelivery() { } // EF Core

    public static int MaxAttempts => Waits.Length + 1;

    /// <summary>Also the message id the receiver sees (<c>webhook-id</c>).</summary>
    public Guid Id { get; private set; }
    public Guid WebhookId { get; private set; }
    public string Event { get; private set; } = "";
    /// <summary>The run it is about; null for a test message.</summary>
    public Guid? ExecutionId { get; private set; }
    public string WorkflowKey { get; private set; } = "";
    public string Body { get; private set; } = "";
    public WebhookDeliveryState State { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public int? HttpStatus { get; private set; }
    public string? Code { get; private set; }
    public long? DurationMs { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public static WebhookDelivery Create(Guid webhookId, string eventType, Guid? executionId, string workflowKey, string body, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        WebhookId = webhookId,
        Event = eventType,
        ExecutionId = executionId,
        WorkflowKey = workflowKey,
        Body = body,
        State = WebhookDeliveryState.Pending,
        CreatedAt = now,
        NextAttemptAt = now,
        ExpiresAt = now + Lifetime,
    };

    public void Delivered(int status, long durationMs, DateTimeOffset now)
    {
        Attempts++;
        (HttpStatus, Code, DurationMs) = (status, null, durationMs);
        State = WebhookDeliveryState.Delivered;
        CompletedAt = now;
    }

    /// <summary>A failed attempt: tried again later, or given up when the attempts are used up (a test message is tried once).</summary>
    public void Failed(string code, int? status, long durationMs, DateTimeOffset now)
    {
        Attempts++;
        (HttpStatus, Code, DurationMs) = (status, code, durationMs);
        if (Event == TestEvent || Attempts > Waits.Length)
        {
            State = WebhookDeliveryState.GivenUp;
            CompletedAt = now;
            return;
        }

        NextAttemptAt = now + Waits[Attempts - 1];
    }

    /// <summary>Too old to be worth sending (<see cref="ExpiresAt"/>). The last attempt's status stays.</summary>
    public void Expire(DateTimeOffset now)
    {
        State = WebhookDeliveryState.GivenUp;
        Code ??= ExpiredCode;
        CompletedAt = now;
    }

    /// <summary>An administrator sends it again: the same id and body, with a fresh set of attempts.</summary>
    public void Resend(DateTimeOffset now)
    {
        if (State == WebhookDeliveryState.Pending)
        {
            throw new DomainRuleException("webhook.delivery_pending", "This message is still waiting to be sent.");
        }

        State = WebhookDeliveryState.Pending;
        Attempts = 0;
        NextAttemptAt = now;
        ExpiresAt = now + Lifetime;
        CompletedAt = null;
    }
}
