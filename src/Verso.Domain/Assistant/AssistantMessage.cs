namespace Verso.Domain.Assistant;

public enum AssistantMessageStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// One question to the Assistant and, once the Worker has asked the model, its answer (ADR 0045). The context is the workspace information the person's
/// roles allow, built and masked by the API when the question was asked; it is stored only so the Worker can send it and is never returned. Only the person
/// who asked reads a message. Rows are deleted after 24 hours.
/// </summary>
public sealed class AssistantMessage
{
    public const int MaxQuestionLength = 2000;
    public const int MaxMessageLength = 500;

    private AssistantMessage() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>Groups the questions of one conversation; the first question's id starts it.</summary>
    public Guid ConversationId { get; private set; }

    public string ConnectionKey { get; private set; } = "";
    public string Model { get; private set; } = "";
    public string Question { get; private set; } = "";

    /// <summary>The workspace context sent with the question (JSON). Never returned by the API.</summary>
    public string Context { get; private set; } = "{}";

    public AssistantMessageStatus Status { get; private set; }

    /// <summary>The model's answer text, once it succeeded.</summary>
    public string? Answer { get; private set; }

    /// <summary>JSON array of <c>{ kind, id }</c> the person may apply; null until it succeeded.</summary>
    public string? Actions { get; private set; }

    /// <summary>How many actions of the model's answer Verso dropped.</summary>
    public int? Dropped { get; private set; }

    public string? Code { get; private set; }
    public string? Message { get; private set; }
    public int? DurationMs { get; private set; }
    public string AskedBy { get; private set; } = "";
    public DateTimeOffset AskedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is AssistantMessageStatus.Succeeded or AssistantMessageStatus.Failed;

    public static AssistantMessage Create(Guid? conversationId, string connectionKey, string model, string question, string context, string actor, DateTimeOffset now)
    {
        var id = Guid.CreateVersion7(now);
        return new AssistantMessage
        {
            Id = id,
            ConversationId = conversationId ?? id,
            ConnectionKey = connectionKey,
            Model = model,
            Question = question,
            Context = context,
            Status = AssistantMessageStatus.Queued,
            AskedBy = actor,
            AskedAt = now,
        };
    }

    public void Start() => Status = AssistantMessageStatus.Running;

    public void Succeed(string answer, string actions, int dropped, int? durationMs, DateTimeOffset now)
    {
        Status = AssistantMessageStatus.Succeeded;
        Answer = answer;
        Actions = actions;
        Dropped = dropped;
        DurationMs = durationMs;
        CompletedAt = now;
    }

    public void Fail(string code, string message, int? durationMs, DateTimeOffset now)
    {
        Status = AssistantMessageStatus.Failed;
        Code = code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        DurationMs = durationMs;
        CompletedAt = now;
    }
}
