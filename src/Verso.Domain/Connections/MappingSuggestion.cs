namespace Verso.Domain.Connections;

public enum MappingSuggestionStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request by a workflow author for mapping suggestions in the Map fields step (ADR 0031). The Worker asks the model on the bank's own server which source
/// field fills which template field. Only field NAMES are stored and sent, never values. The author accepts or rejects each suggestion in the designer:
/// nothing is applied here. Rows are deleted after 24 hours.
/// </summary>
public sealed class MappingSuggestion
{
    public const int MaxMessageLength = 500;

    private MappingSuggestion() { } // EF Core

    public Guid Id { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public string Model { get; private set; } = "";
    /// <summary>JSON array of the source field paths (names only).</summary>
    public string SourceFields { get; private set; } = "[]";
    /// <summary>JSON array of the template field paths still to fill (names only).</summary>
    public string TargetFields { get; private set; } = "[]";
    public MappingSuggestionStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    /// <summary>JSON array of <c>{ from, to, transform }</c> that passed Verso's checks; null until it succeeded.</summary>
    public string? Suggestions { get; private set; }
    /// <summary>How many rows of the model's answer Verso dropped (unknown field, duplicate destination, unknown transform).</summary>
    public int? Dropped { get; private set; }
    public int? DurationMs { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is MappingSuggestionStatus.Succeeded or MappingSuggestionStatus.Failed;

    public static MappingSuggestion Create(string connectionKey, string model, string sourceFields, string targetFields, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionKey = connectionKey,
        Model = model,
        SourceFields = sourceFields,
        TargetFields = targetFields,
        Status = MappingSuggestionStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = MappingSuggestionStatus.Running;

    public void Succeed(string suggestions, int dropped, int? durationMs, DateTimeOffset now)
    {
        Status = MappingSuggestionStatus.Succeeded;
        Suggestions = suggestions;
        Dropped = dropped;
        DurationMs = durationMs;
        CompletedAt = now;
    }

    public void Fail(string code, string message, int? durationMs, DateTimeOffset now)
    {
        Status = MappingSuggestionStatus.Failed;
        Code = code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        DurationMs = durationMs;
        CompletedAt = now;
    }
}
