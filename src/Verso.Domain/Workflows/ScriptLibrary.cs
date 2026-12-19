namespace Verso.Domain.Workflows;

/// <summary>
/// The workspace's shared JavaScript functions (ADR 0051): one row, id <see cref="SingletonId"/>, holding the JavaScript that every Transform data
/// "Run JavaScript" rule can call, as several named files (ADR 0054) kept as JSON in <see cref="Files"/> (<c>[{ name, script }]</c>, in order).
/// Workflow versions copy them when they are published. No row means no shared functions. Each save is the next <see cref="Revision"/>; the files
/// are checked by the service. Never deleted (the workflows schema denies DELETE).
/// </summary>
public sealed class ScriptLibrary
{
    public const int SingletonId = 1;

    private ScriptLibrary() { } // EF Core

    public int Id { get; private set; }

    /// <summary>
    /// The single text of ADR 0051, before the functions were split into files. Kept as it was (the migration <c>ScriptLibraryFiles</c> copied it
    /// into <see cref="Files"/>), never read again, empty for a row created since.
    /// </summary>
    public string Script { get; private set; } = "";

    /// <summary>The files, as JSON <c>[{ "name": …, "script": … }]</c> in the order they run.</summary>
    public string Files { get; private set; } = "[]";

    /// <summary>1 for the first save, then 2, 3… What a workflow version froze is compared by this number.</summary>
    public int Revision { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    /// <summary>Optimistic concurrency token: two administrators saving at once can't both win.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public static ScriptLibrary Create(string files, string actor, DateTimeOffset now) =>
        new() { Id = SingletonId, Files = files, Revision = 1, UpdatedAt = now, UpdatedBy = actor };

    public void Update(string files, string actor, DateTimeOffset now)
    {
        Files = files;
        Revision++;
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}
