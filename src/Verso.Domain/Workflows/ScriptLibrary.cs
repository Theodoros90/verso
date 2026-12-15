namespace Verso.Domain.Workflows;

/// <summary>
/// The workspace's shared JavaScript functions (ADR 0051): one row, id <see cref="SingletonId"/>, holding the JavaScript that every Transform data
/// "Run JavaScript" rule can call. Workflow versions copy it when they are published. No row means no shared functions. Each save is the next
/// <see cref="Revision"/>; the text is checked by the service. Never deleted (the workflows schema denies DELETE).
/// </summary>
public sealed class ScriptLibrary
{
    public const int SingletonId = 1;

    private ScriptLibrary() { } // EF Core

    public int Id { get; private set; }
    public string Script { get; private set; } = "";

    /// <summary>1 for the first save, then 2, 3… What a workflow version froze is compared by this number.</summary>
    public int Revision { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    /// <summary>Optimistic concurrency token: two administrators saving at once can't both win.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public static ScriptLibrary Create(string script, string actor, DateTimeOffset now) =>
        new() { Id = SingletonId, Script = script, Revision = 1, UpdatedAt = now, UpdatedBy = actor };

    public void Update(string script, string actor, DateTimeOffset now)
    {
        Script = script;
        Revision++;
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}
