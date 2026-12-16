namespace Verso.Domain.Workflows;

/// <summary>
/// A shared database command (ADR 0052): one SELECT or one stored procedure that only reads, on a Database connection, kept once by an administrator and used
/// by the Run command steps of any workflow. Workflow versions copy it when they are published. Each save is the next <see cref="Revision"/>; the content is
/// checked by the service. Deactivated, never deleted (the workflows schema denies DELETE).
/// </summary>
public sealed class DatabaseCommand
{
    private DatabaseCommand() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>What a Run command step stores; never changes.</summary>
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Description { get; private set; } = "";

    /// <summary>The key of the Database connection it runs on.</summary>
    public string Connection { get; private set; } = "";

    /// <summary><c>query</c> or <c>procedure</c>.</summary>
    public string Kind { get; private set; } = "";

    /// <summary>The SELECT, or the procedure's name.</summary>
    public string Text { get; private set; } = "";

    /// <summary>The names of the values a step must give, without the <c>@</c>, separated by commas.</summary>
    public string Parameters { get; private set; } = "";
    public int MaxRows { get; private set; }
    public int TimeoutSeconds { get; private set; }
    public bool IsActive { get; private set; }

    /// <summary>1 when created, then 2, 3… per save.</summary>
    public int Revision { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    /// <summary>Optimistic concurrency token: two administrators saving at once can't both win.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public DatabaseCommandContent Content => new(Name, Description, Connection, Kind, Text, Parameters, MaxRows, TimeoutSeconds);

    public static DatabaseCommand Create(string key, DatabaseCommandContent content, string actor, DateTimeOffset now)
    {
        var command = new DatabaseCommand { Id = Guid.CreateVersion7(now), Key = key, IsActive = true, CreatedAt = now, CreatedBy = actor };
        command.Update(content, actor, now);
        return command;
    }

    public void Update(DatabaseCommandContent content, string actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        (Name, Description, Connection, Kind, Text, Parameters, MaxRows, TimeoutSeconds) = content;
        Revision++;
        UpdatedAt = now;
        UpdatedBy = actor;
    }

    /// <summary>Returns false when nothing changed. Not a new revision: what the command does is the same.</summary>
    public bool SetActive(bool active, string actor, DateTimeOffset now)
    {
        if (IsActive == active)
        {
            return false;
        }

        IsActive = active;
        UpdatedAt = now;
        UpdatedBy = actor;
        return true;
    }
}

/// <summary>What an administrator types for a shared database command (ADR 0052).</summary>
public sealed record DatabaseCommandContent(string Name, string Description, string Connection, string Kind, string Text, string Parameters, int MaxRows, int TimeoutSeconds);
