using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Domain.Audit;
using Verso.Domain.Workflows;

namespace Verso.Application.Workflows;

// Shared database commands (ADR 0052, docs/api.md#database-commands): a SELECT or a stored procedure kept once and used by the Run command step of any workflow.

/// <param name="Text">The SELECT, or the procedure's name.</param>
/// <param name="Parameters">The values a step must give, without the <c>@</c>.</param>
/// <param name="Workflows">Workflows whose latest published version uses it.</param>
/// <param name="Outdated">Of those, the ones published with other content: what "republish" would publish again.</param>
public sealed record DatabaseCommandDto(
    string Key, string Name, string Description, string Connection, string Kind, string Text, IReadOnlyList<string> Parameters, int MaxRows, int TimeoutSeconds,
    bool IsActive, int Revision, DateTimeOffset UpdatedAt, string UpdatedBy, int Workflows, int Outdated);

/// <param name="Key">Only used when creating: a key never changes.</param>
/// <param name="Parameters">Only used for a procedure; a query's are the <c>@names</c> in its text.</param>
/// <param name="Revision">Only used when updating: the revision this replaces, so a save over someone else's is refused.</param>
public sealed record SaveDatabaseCommandRequest(
    string? Key, string? Name, string? Description, string? Connection, string? Kind, string? Text, IReadOnlyList<string>? Parameters, int? MaxRows,
    int? TimeoutSeconds, int? Revision);

/// <summary>A workflow a republish left as it was, because its step doesn't give exactly the values the command needs now.</summary>
public sealed record SkippedWorkflowDto(Guid WorkflowId, string Key, string Name);

public sealed record DatabaseCommandRepublishDto(int Revision, IReadOnlyList<RepublishedWorkflowDto> Workflows, IReadOnlyList<SkippedWorkflowDto> Skipped);

/// <summary>
/// Administrators keep the shared database commands; Run command steps name one by its key. Commands only read: the text passes <see cref="SqlGuard"/> (or the
/// procedure name check) here and again in the Worker, which runs it in the always-rolled-back transaction of ADR 0019 / 0039. Publishing a workflow freezes the
/// commands it uses (<see cref="DatabaseCommandFreezer"/>); <see cref="RepublishAsync"/> brings a changed one to the workflows already published.
/// </summary>
public sealed partial class DatabaseCommandService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "DatabaseCommand";
    public const string KeyPattern = "^[a-z][a-z0-9-]{0,47}$";
    private const int DefaultTimeoutSeconds = 15;

    public static class Actions
    {
        public const string Created = "DatabaseCommandCreated";
        public const string Changed = "DatabaseCommandChanged";
        public const string Deactivated = "DatabaseCommandDeactivated";
        public const string Activated = "DatabaseCommandActivated";
        public const string Republished = "DatabaseCommandWorkflowsRepublished";
    }

    /// <summary>A workflow's latest published version and the commands it froze.</summary>
    private sealed record Usage(Guid WorkflowId, IReadOnlyDictionary<string, FrozenCommand> Frozen)
    {
        public bool IsOutdated(string key, FrozenCommand current) => Frozen.TryGetValue(key, out var frozen) && !frozen.DoesTheSameAs(current);
    }

    public async Task<IReadOnlyList<DatabaseCommandDto>> ListAsync(CancellationToken ct)
    {
        var commands = await db.DatabaseCommands.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
        var usage = commands.Count == 0 ? [] : await UsageAsync(ct);
        return [.. commands.Select(c => ToDto(c, usage))];
    }

    public async Task<Result<DatabaseCommandDto>> CreateAsync(SaveDatabaseCommandRequest request, CancellationToken ct)
    {
        var (content, errors) = await ReadAsync(request, ct);
        var key = request.Key?.Trim() ?? "";
        if (!KeyRegex().IsMatch(key))
        {
            errors["key"] = ["Use lower-case letters, digits and -, starting with a letter (at most 48 characters)."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (await db.DatabaseCommands.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var command = DatabaseCommand.Create(key, content!, user.Id, now);
        db.DatabaseCommands.Add(command);
        Audit(Actions.Created, key, now, new { revision = command.Revision, to = content });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.DatabaseCommands.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(command, []);
    }

    public async Task<Result<DatabaseCommandDto>> UpdateAsync(string key, SaveDatabaseCommandRequest request, CancellationToken ct)
    {
        if (await db.DatabaseCommands.SingleOrDefaultAsync(c => c.Key == key, ct) is not { } command)
        {
            return NotFound(key);
        }

        var (content, errors) = await ReadAsync(request, ct);
        if (request.Revision is null)
        {
            errors["revision"] = ["Give the revision you changed."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (request.Revision != command.Revision)
        {
            return Changed();
        }

        var before = command.Content;
        if (before != content)
        {
            var now = clock.GetUtcNow();
            command.Update(content!, user.Id, now);
            // SQL text and names an administrator wrote, never run data, so the audit keeps both versions for a reviewer.
            Audit(Actions.Changed, key, now, new { revision = command.Revision, from = before, to = content });
            if (await SaveAsync(ct) is { } conflict)
            {
                return conflict;
            }
        }

        return ToDto(command, await UsageAsync(ct));
    }

    /// <summary>A deactivated command can't be published in a workflow any more; versions already published keep running their copy.</summary>
    public async Task<Result<DatabaseCommandDto>> SetActiveAsync(string key, bool active, CancellationToken ct)
    {
        if (await db.DatabaseCommands.SingleOrDefaultAsync(c => c.Key == key, ct) is not { } command)
        {
            return NotFound(key);
        }

        var now = clock.GetUtcNow();
        if (command.SetActive(active, user.Id, now))
        {
            Audit(active ? Actions.Activated : Actions.Deactivated, key, now, new { revision = command.Revision });
            if (await SaveAsync(ct) is { } conflict)
            {
                return conflict;
            }
        }

        return ToDto(command, await UsageAsync(ct));
    }

    /// <summary>
    /// Publishes again every workflow whose latest published version froze other content of this command: the same definition, formats and other frozen parts
    /// with the current command, as the next version number. Drafts are left as they are. A workflow whose step doesn't give exactly the values the command
    /// needs now is skipped and reported (its author has to change the step), because every run of it would fail.
    /// </summary>
    public async Task<Result<DatabaseCommandRepublishDto>> RepublishAsync(string key, CancellationToken ct)
    {
        if (await db.DatabaseCommands.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, ct) is not { } command)
        {
            return NotFound(key);
        }

        if (!command.IsActive)
        {
            return AppError.Conflict("database_command.inactive", $"The command '{key}' is deactivated. Activate it before publishing workflows with it.");
        }

        var current = DatabaseCommandFreezer.Freeze(command);
        var outdated = (await UsageAsync(ct)).Where(u => u.IsOutdated(key, current)).Select(u => u.WorkflowId).ToList();
        var workflows = await db.Workflows.Include(w => w.Versions).Where(w => outdated.Contains(w.Id)).OrderBy(w => w.Key).ToListAsync(ct);

        var now = clock.GetUtcNow();
        var done = new List<RepublishedWorkflowDto>();
        var skipped = new List<SkippedWorkflowDto>();
        foreach (var workflow in workflows)
        {
            var source = workflow.LatestPublished!;
            var steps = WorkflowDefinitionParser.Parse(source.Definition).Definition!.Nodes.Where(n => RunCommandStep.Uses(n, key));
            if (steps.Any(n => RunCommandStep.ParameterProblem(n.Config, current.Parameters) is not null))
            {
                skipped.Add(new SkippedWorkflowDto(workflow.Id, workflow.Key, workflow.Name));
                continue;
            }

            // Only this command moves on; the workflow's other commands stay as they were frozen.
            var frozen = new Dictionary<string, FrozenCommand>(DatabaseCommandFreezer.Read(source.Commands), StringComparer.Ordinal) { [key] = current };
            var version = workflow.Republish(source.Scripts, DatabaseCommandFreezer.Write(frozen), source.ExcelTemplates, user.Id, now);
            db.AuditEntries.Add(AuditEntry.Record(
                WorkflowService.Actions.Published, WorkflowService.EntityType, workflow.Id.ToString(), user.Id, user.Name, now,
                JsonSerializer.Serialize(new
                {
                    versionId = version.Id, versionNumber = version.VersionNumber, contentHash = version.ContentHash,
                    databaseCommands = new[] { DatabaseCommandFreezer.AuditDetails(key, current) },
                }),
                Activity.Current?.TraceId.ToHexString()));
            done.Add(new RepublishedWorkflowDto(workflow.Id, workflow.Key, workflow.Name, version.VersionNumber!.Value));
        }

        if (done.Count > 0)
        {
            Audit(Actions.Republished, key, now, new { revision = current.Revision, workflows = done.Select(d => new { d.Key, d.VersionNumber }), skipped = skipped.Select(s => s.Key) });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A workflow was published by someone else at the same moment: its version number is taken. Nothing was saved.
                return AppError.Conflict("database_command.republish_conflict", "A workflow was published at the same moment. Try again.");
            }
        }

        return new DatabaseCommandRepublishDto(current.Revision, done, skipped);
    }

    /// <summary>Checks and tidies what was typed. The content is null when there are errors.</summary>
    private async Task<(DatabaseCommandContent? Content, Dictionary<string, string[]> Errors)> ReadAsync(SaveDatabaseCommandRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
        {
            errors["name"] = ["Enter a name (at most 100 characters)."];
        }

        var description = request.Description?.Trim() ?? "";
        if (description.Length > 500)
        {
            errors["description"] = ["At most 500 characters."];
        }

        var maxRows = request.MaxRows ?? 1;
        if (maxRows is < 1 or > DatabaseQueryService.MaxRowsLimit)
        {
            errors["maxRows"] = [$"From 1 to {DatabaseQueryService.MaxRowsLimit}."];
        }

        var timeout = request.TimeoutSeconds ?? DefaultTimeoutSeconds;
        if (timeout is < 1 or > DatabaseQueryService.MaxTimeoutSeconds)
        {
            errors["timeoutSeconds"] = [$"From 1 to {DatabaseQueryService.MaxTimeoutSeconds} seconds."];
        }

        var kind = request.Kind ?? "";
        var text = request.Text?.Trim() ?? "";
        IReadOnlyList<string> parameters = [];
        if (kind == RunCommandStep.Query)
        {
            var check = SqlGuard.Check(text);
            parameters = check.Parameters;
            if ((check.Ok ? ParameterNamesProblem(parameters) : text.Length == 0 ? "Type one SELECT." : check.Message ?? "This query isn't allowed.") is { } problem)
            {
                errors["text"] = [problem];
            }
        }
        else if (kind == RunCommandStep.Procedure)
        {
            if (StoredProcedureStep.CheckName(text) is { } bad)
            {
                errors["text"] = [bad.Message];
            }

            parameters = [.. (request.Parameters ?? []).Select(p => (p ?? "").Trim().TrimStart('@')).Where(p => p.Length > 0)];
            if (ParameterNamesProblem(parameters) is { } problem)
            {
                errors["parameters"] = [problem];
            }
        }
        else
        {
            errors["kind"] = ["Choose a query or a stored procedure."];
        }

        var connectionKey = request.Connection?.Trim() ?? "";
        var connection = await db.DatabaseConnections.AsNoTracking().Where(c => c.Key == connectionKey && c.IsActive)
            .Select(c => new { c.Provider, c.AllowProcedures }).SingleOrDefaultAsync(ct);
        if (connection is null)
        {
            errors["connection"] = ["Choose an active database connection."];
        }
        else if (kind == RunCommandStep.Procedure && !StoredProcedureStep.Providers.Contains(connection.Provider))
        {
            errors["connection"] = ["Stored procedures can be called on SQL Server and MySQL / MariaDB connections only."];
        }
        else if (kind == RunCommandStep.Procedure && !connection.AllowProcedures)
        {
            errors["connection"] = ["Stored procedures are switched off for this connection. Switch them on in Connections first."];
        }

        return (errors.Count > 0 ? null : new DatabaseCommandContent(name, description, connectionKey, kind, text, string.Join(',', parameters), maxRows, timeout), errors);
    }

    private static string? ParameterNamesProblem(IReadOnlyList<string> names) =>
        names.Count > DatabaseQueryStep.MaxParameters ? $"At most {DatabaseQueryStep.MaxParameters} parameters."
        : names.FirstOrDefault(n => !ParameterRegex().IsMatch(n)) is { } bad ? $"'{(bad.Length > 40 ? bad[..40] + "…" : bad)}' isn't a valid parameter name. Use letters, digits and underscores."
        : names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice ? $"Parameter '{twice.Key}' is used twice (upper and lower case count as the same)."
        : null;

    /// <summary>The latest published version of each workflow, when it froze any command (one with a Run command step always did).</summary>
    private async Task<List<Usage>> UsageAsync(CancellationToken ct)
    {
        var published = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published)
            .Select(v => new { v.WorkflowId, v.VersionNumber, v.Id })
            .ToListAsync(ct);
        var latestIds = published.GroupBy(v => v.WorkflowId).Select(g => g.MaxBy(v => v.VersionNumber)!.Id).ToList();
        var candidates = await db.WorkflowVersions.AsNoTracking()
            .Where(v => latestIds.Contains(v.Id) && v.Commands != null)
            .Select(v => new { v.WorkflowId, v.Commands })
            .ToListAsync(ct);
        return [.. candidates.Select(c => new Usage(c.WorkflowId, DatabaseCommandFreezer.Read(c.Commands)))];
    }

    private static DatabaseCommandDto ToDto(DatabaseCommand c, IReadOnlyList<Usage> usage)
    {
        var current = DatabaseCommandFreezer.Freeze(c);
        return new(c.Key, c.Name, c.Description, c.Connection, c.Kind, c.Text, current.Parameters, c.MaxRows, c.TimeoutSeconds, c.IsActive, c.Revision, c.UpdatedAt, c.UpdatedBy,
            usage.Count(u => u.Frozen.ContainsKey(c.Key)), usage.Count(u => u.IsOutdated(c.Key, current)));
    }

    private async Task<AppError?> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Changed(); // saved by someone else at the same moment
        }
    }

    private void Audit(string action, string key, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, EntityType, key, user.Id, user.Name, now, JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(string key) => AppError.NotFound("database_command.not_found", $"There is no database command '{key}'.");

    private static AppError KeyTaken(string key) => AppError.Conflict("database_command.key_taken", $"There is already a database command with the key '{key}'.");

    private static AppError Changed() =>
        AppError.Conflict("database_command.changed", "The command was changed by someone else. Close this form, open the command again and make your change there.");

    [GeneratedRegex(KeyPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterRegex();
}

/// <summary>A shared database command as frozen on a workflow version (ADR 0052): all a run needs.</summary>
public sealed record FrozenCommand(int Revision, string Connection, string Kind, string Text, IReadOnlyList<string> Parameters, int MaxRows, int TimeoutSeconds)
{
    /// <summary>Whether a run would do the same with either: a new name or description makes a new revision but changes nothing for a workflow.</summary>
    public bool DoesTheSameAs(FrozenCommand other) =>
        Connection == other.Connection && Kind == other.Kind && Text == other.Text && MaxRows == other.MaxRows && TimeoutSeconds == other.TimeoutSeconds
        && Parameters.SequenceEqual(other.Parameters, StringComparer.Ordinal);
}

/// <summary>A shared database command as the graph validator sees it.</summary>
public sealed record DatabaseCommandRef(bool IsActive, IReadOnlyList<string> Parameters);

/// <summary>
/// Freezes and reads the shared database commands a workflow uses (ADR 0052), as JSON <c>{ key: { revision, connection, kind, text, parameters, maxRows,
/// timeoutSeconds } }</c>. Publishing freezes the current ones on the version; its runs use that copy. Test runs use the current ones.
/// </summary>
public static class DatabaseCommandFreezer
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static FrozenCommand Freeze(DatabaseCommand c) =>
        new(c.Revision, c.Connection, c.Kind, c.Text, c.Parameters.Split(',', StringSplitOptions.RemoveEmptyEntries), c.MaxRows, c.TimeoutSeconds);

    /// <summary>The current content of the commands this definition's Run command steps name; a key that doesn't exist is left out.</summary>
    public static async Task<IReadOnlyDictionary<string, FrozenCommand>> CurrentAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct) =>
        (await LoadAsync(db, definition, ct)).ToDictionary(c => c.Key, Freeze, StringComparer.Ordinal);

    /// <summary>What the graph validator needs to know about the commands this definition names.</summary>
    public static async Task<IReadOnlyDictionary<string, DatabaseCommandRef>> RefsAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct) =>
        (await LoadAsync(db, definition, ct)).ToDictionary(c => c.Key, c => new DatabaseCommandRef(c.IsActive, Freeze(c).Parameters), StringComparer.Ordinal);

    private static async Task<List<DatabaseCommand>> LoadAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct)
    {
        var keys = definition.Nodes.Where(n => n.Type == NodeCatalog.RunCommand).Select(n => RunCommandStep.Command(n.Config)).Where(k => k.Length > 0).Distinct().ToList();
        return keys.Count == 0 ? [] : await db.DatabaseCommands.AsNoTracking().Where(c => keys.Contains(c.Key)).ToListAsync(ct);
    }

    public static string? Write(IReadOnlyDictionary<string, FrozenCommand> commands) =>
        commands.Count == 0 ? null : JsonSerializer.Serialize(commands, Json);

    public static IReadOnlyDictionary<string, FrozenCommand> Read(string? json) =>
        json is null ? new Dictionary<string, FrozenCommand>() : JsonSerializer.Deserialize<Dictionary<string, FrozenCommand>>(json, Json)!;

    /// <summary>What a publish audit entry says about a command: what runs and where; never a parameter path or value.</summary>
    public static object AuditDetails(string key, FrozenCommand c) => new { key, revision = c.Revision, connection = c.Connection, kind = c.Kind, text = c.Text };
}
