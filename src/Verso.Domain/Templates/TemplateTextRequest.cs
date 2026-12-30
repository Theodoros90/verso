namespace Verso.Domain.Templates;

public enum TemplateTextStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>What a template author asks for (ADR 0093). <paramref name="Fields"/>: JSON array of <c>{ path, type }</c>, names and types only, never values.</summary>
public sealed record TemplateTextOrder(
    Guid TemplateId, bool Email, string ConnectionKey, string Model, string Language, string Tone, string Length, string Description, string Fields);

/// <summary>
/// A template author's request for a first version of a letter's or email's wording (Write with AI, ADR 0093). The Worker asks the model; the author edits the
/// answer in the designer and inserts it. Nothing is applied here. Only the author who asked reads it, and it is deleted after 24 hours.
/// </summary>
public sealed class TemplateTextRequest
{
    public const int MaxMessageLength = 500;
    public const int MaxDescriptionLength = 1000;

    private TemplateTextRequest() { } // EF Core

    public Guid Id { get; private set; }
    /// <summary>No foreign key: a request must never keep an unused template from being deleted (ADR 0058).</summary>
    public Guid TemplateId { get; private set; }
    /// <summary>An email template: the model also writes a subject and a preview text.</summary>
    public bool Email { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public string Model { get; private set; } = "";
    public string Language { get; private set; } = "";
    public string Tone { get; private set; } = "";
    public string Length { get; private set; } = "";
    public string Description { get; private set; } = "";
    public string Fields { get; private set; } = "[]";
    public TemplateTextStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    /// <summary>The text as JSON, <c>{ subject, previewText, parts: [ { kind, text } ] }</c>; null until it succeeded.</summary>
    public string? Answer { get; private set; }
    public int? DurationMs { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is TemplateTextStatus.Succeeded or TemplateTextStatus.Failed;

    public TemplateTextOrder Order => new(TemplateId, Email, ConnectionKey, Model, Language, Tone, Length, Description, Fields);

    public static TemplateTextRequest Create(TemplateTextOrder order, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new TemplateTextRequest
        {
            Id = Guid.CreateVersion7(now),
            TemplateId = order.TemplateId,
            Email = order.Email,
            ConnectionKey = order.ConnectionKey,
            Model = order.Model,
            Language = order.Language,
            Tone = order.Tone,
            Length = order.Length,
            Description = order.Description,
            Fields = order.Fields,
            Status = TemplateTextStatus.Queued,
            RequestedBy = actor,
            RequestedAt = now,
        };
    }

    public void Start() => Status = TemplateTextStatus.Running;

    public void Succeed(string answer, int? durationMs, DateTimeOffset now)
    {
        Status = TemplateTextStatus.Succeeded;
        Answer = answer;
        DurationMs = durationMs;
        CompletedAt = now;
    }

    public void Fail(string code, string message, int? durationMs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(message);
        Status = TemplateTextStatus.Failed;
        Code = code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        DurationMs = durationMs;
        CompletedAt = now;
    }
}
