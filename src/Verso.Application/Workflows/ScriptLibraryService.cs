using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Domain.Audit;
using Verso.Domain.Workflows;

namespace Verso.Application.Workflows;

// Shared JavaScript functions (ADR 0051, docs/api.md#shared-javascript-functions): JavaScript that every Run JavaScript rule can call, kept as several
// named files (ADR 0054).

/// <summary>One file of shared functions: a name for people and error messages, and its JavaScript.</summary>
public sealed record ScriptFileDto(string Name, string Script);

/// <param name="Files">In the order they run before each rule.</param>
/// <param name="Revision">0 while nothing was ever saved.</param>
/// <param name="Workflows">Workflows whose latest published version has a Run JavaScript rule.</param>
/// <param name="Outdated">Of those, the ones published with another revision: what "republish" would publish again.</param>
public sealed record ScriptLibraryDto(IReadOnlyList<ScriptFileDto> Files, int Revision, DateTimeOffset? UpdatedAt, string? UpdatedBy, int Workflows, int Outdated);

/// <param name="Files">Every file, in the order they run: the whole set replaces the current one (a file left out is removed).</param>
/// <param name="Revision">The revision this replaces (0 when nothing was saved yet): a save over someone else's is refused.</param>
public sealed record UpdateScriptLibraryRequest(IReadOnlyList<ScriptFileDto?>? Files, int? Revision);

public sealed record RepublishedWorkflowDto(Guid WorkflowId, string Key, string Name, int VersionNumber);

public sealed record ScriptLibraryRepublishDto(int Revision, IReadOnlyList<RepublishedWorkflowDto> Workflows);

/// <summary>
/// Administrators keep the shared JavaScript functions; Run JavaScript rules call them. Publishing a workflow with a JavaScript rule freezes the
/// current text on the version (<see cref="ScriptLibraryFreezer"/>), so a change affects only versions published afterwards;
/// <see cref="RepublishAsync"/> publishes again the workflows still on another revision. Every change is audited with the old and new text.
/// </summary>
public sealed class ScriptLibraryService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "ScriptLibrary";

    public static class Actions
    {
        public const string Changed = "ScriptLibraryChanged";
        public const string Republished = "ScriptLibraryWorkflowsRepublished";
    }

    public async Task<ScriptLibraryDto> GetAsync(CancellationToken ct)
    {
        var row = await db.ScriptLibraries.AsNoTracking().SingleOrDefaultAsync(s => s.Id == ScriptLibrary.SingletonId, ct);
        var usage = await LatestPublishedUsingScriptsAsync(ct);
        var revision = row?.Revision ?? 0;
        var files = ScriptLibraryFreezer.ParseFiles(row?.Files).Select(f => new ScriptFileDto(f.Name, f.Script)).ToList();
        return new(files, revision, row?.UpdatedAt, row?.UpdatedBy, usage.Count, usage.Count(u => u.Revision != revision));
    }

    public async Task<Result<ScriptLibraryDto>> UpdateAsync(UpdateScriptLibraryRequest request, CancellationToken ct)
    {
        var files = (request.Files ?? []).Select(f => new ScriptFile((f?.Name ?? "").Trim(), f?.Script ?? "")).ToList();
        var errors = Validate(files);
        if (request.Revision is not >= 0)
        {
            errors["revision"] = ["Give the revision you changed (0 when nothing was saved yet)."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var row = await db.ScriptLibraries.SingleOrDefaultAsync(s => s.Id == ScriptLibrary.SingletonId, ct);
        var current = row?.Revision ?? 0;
        if (request.Revision != current)
        {
            return Changed();
        }

        var json = ScriptLibraryFreezer.WriteFiles(files);
        if (row is not null && row.Files == json)
        {
            return await GetAsync(ct); // nothing changed: no new revision, no audit row
        }

        var now = clock.GetUtcNow();
        var before = ScriptLibraryFreezer.ParseFiles(row?.Files);
        if (row is null)
        {
            row = ScriptLibrary.Create(json, user.Id, now);
            db.ScriptLibraries.Add(row);
        }
        else
        {
            row.Update(json, user.Id, now);
        }

        // The files are code an administrator wrote, never run data, so the audit keeps both versions for a reviewer.
        Audit(Actions.Changed, now, new
        {
            fromRevision = current, revision = row.Revision, sha256 = ScriptLibraryFreezer.Sha256(files),
            from = before.Select(f => new { name = f.Name, script = f.Script }), to = files.Select(f => new { name = f.Name, script = f.Script }),
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Changed(); // saved by someone else at the same moment
        }

        return await GetAsync(ct);
    }

    private static Dictionary<string, string[]> Validate(List<ScriptFile> files)
    {
        var errors = new Dictionary<string, string[]>();
        if (files.Count > ScriptLimits.MaxLibraryFiles)
        {
            errors["files"] = [$"At most {ScriptLimits.MaxLibraryFiles} files."];
        }

        if (files.Sum(f => f.Script.Length) > ScriptLimits.MaxLibraryLength)
        {
            errors["files"] = [$"At most {ScriptLimits.MaxLibraryLength:N0} characters in all the files together."];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Count; i++)
        {
            var name = files[i].Name;
            if (name.Length == 0)
            {
                errors[$"files[{i}].name"] = ["Give the file a name."];
            }
            else if (name.Length > ScriptLimits.MaxLibraryFileName || name.Any(c => char.IsControl(c) || c == '\''))
            {
                errors[$"files[{i}].name"] = [$"At most {ScriptLimits.MaxLibraryFileName} characters, no quotes (')."];
            }
            else if (!seen.Add(name))
            {
                errors[$"files[{i}].name"] = ["Another file has this name."];
            }
        }

        return errors;
    }

    /// <summary>
    /// Publishes again every workflow whose latest published version has a Run JavaScript rule and froze another revision (or none): the same
    /// definition and formats with the current functions, as the next version number. Drafts are left as they are; new runs use the new version.
    /// </summary>
    public async Task<Result<ScriptLibraryRepublishDto>> RepublishAsync(CancellationToken ct)
    {
        var current = await ScriptLibraryFreezer.CurrentAsync(db, ct);
        var revision = current?.Revision ?? 0;
        var outdated = (await LatestPublishedUsingScriptsAsync(ct)).Where(u => u.Revision != revision).Select(u => u.WorkflowId).ToList();
        var workflows = await db.Workflows.Include(w => w.Versions).Where(w => outdated.Contains(w.Id)).OrderBy(w => w.Key).ToListAsync(ct);

        var now = clock.GetUtcNow();
        var frozen = ScriptLibraryFreezer.Write(current);
        var done = new List<RepublishedWorkflowDto>();
        foreach (var workflow in workflows)
        {
            var version = workflow.Republish(frozen, workflow.LatestPublished!.Commands, workflow.LatestPublished!.ExcelTemplates, user.Id, now);
            db.AuditEntries.Add(AuditEntry.Record(
                WorkflowService.Actions.Published, WorkflowService.EntityType, workflow.Id.ToString(), user.Id, user.Name, now,
                JsonSerializer.Serialize(new
                {
                    versionId = version.Id, versionNumber = version.VersionNumber, contentHash = version.ContentHash,
                    scriptLibrary = new { revision, sha256 = ScriptLibraryFreezer.Sha256(current?.Files ?? []) },
                }),
                Activity.Current?.TraceId.ToHexString()));
            done.Add(new RepublishedWorkflowDto(workflow.Id, workflow.Key, workflow.Name, version.VersionNumber!.Value));
        }

        if (done.Count > 0)
        {
            Audit(Actions.Republished, now, new { revision, workflows = done.Select(d => new { d.Key, d.VersionNumber }) });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A workflow was published by someone else at the same moment: its version number is taken. Nothing was saved.
                return AppError.Conflict("script_library.republish_conflict", "A workflow was published at the same moment. Try again.");
            }
        }

        return new ScriptLibraryRepublishDto(revision, done);
    }

    /// <summary>Each workflow whose latest published version has a Run JavaScript rule, and the revision it froze (0 for none).</summary>
    private async Task<List<(Guid WorkflowId, int Revision)>> LatestPublishedUsingScriptsAsync(CancellationToken ct)
    {
        var published = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published)
            .Select(v => new { v.WorkflowId, v.VersionNumber, v.Id })
            .ToListAsync(ct);
        var latestIds = published.GroupBy(v => v.WorkflowId).Select(g => g.MaxBy(v => v.VersionNumber)!.Id).ToList();
        // Only definitions that can hold a script rule leave the database.
        var candidates = await db.WorkflowVersions.AsNoTracking()
            .Where(v => latestIds.Contains(v.Id) && v.Definition.Contains("\"" + DataTransformer.Script + "\""))
            .Select(v => new { v.WorkflowId, v.Definition, v.Scripts })
            .ToListAsync(ct);
        return [.. candidates
            .Where(c => ScriptLibraryFreezer.UsesScripts(c.Definition))
            .Select(c => (c.WorkflowId, ScriptLibraryFreezer.Read(c.Scripts)?.Revision ?? 0))];
    }

    private void Audit(string action, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, ScriptLibrary.SingletonId.ToString(CultureInfo.InvariantCulture), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError Changed() =>
        AppError.Conflict("script_library.changed", "The shared functions were changed by someone else. Reload them, make your change again and save.");
}

/// <summary>The shared JavaScript functions as frozen on a workflow version (ADR 0051): its files in order (ADR 0054).</summary>
public sealed record FrozenScripts(int Revision, IReadOnlyList<ScriptFile> Files)
{
    public bool Equals(FrozenScripts? other) => other is not null && Revision == other.Revision && Files.SequenceEqual(other.Files);

    public override int GetHashCode() => HashCode.Combine(Revision, Files.Count);
}

/// <summary>
/// Freezes and reads the shared JavaScript functions (ADR 0051). Publishing a workflow with a Run JavaScript rule freezes the current files on the
/// version; its runs use that copy. Test runs use the current files.
/// </summary>
public static class ScriptLibraryFreezer
{
    /// <summary>The name a version frozen before ADR 0054 gives its single text when read as a file.</summary>
    public const string LegacyFileName = "Shared functions";

    /// <summary>The current functions; null when none were ever saved or every file is empty.</summary>
    public static async Task<FrozenScripts?> CurrentAsync(IVersoDbContext db, CancellationToken ct)
    {
        var row = await db.ScriptLibraries.AsNoTracking().Where(s => s.Id == ScriptLibrary.SingletonId)
            .Select(s => new { s.Revision, s.Files }).SingleOrDefaultAsync(ct);
        var files = ParseFiles(row?.Files);
        return row is null || files.All(f => f.Script.Trim().Length == 0) ? null : new FrozenScripts(row.Revision, files);
    }

    /// <summary>What to freeze on a version of this definition: the current functions when it has a Run JavaScript rule, otherwise null.</summary>
    public static async Task<string?> FreezeAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct) =>
        UsesScripts(definition) ? Write(await CurrentAsync(db, ct)) : null;

    public static bool UsesScripts(ParsedDefinition definition) =>
        definition.Nodes.Any(n => n.Type == NodeCatalog.TransformData && DataTransformer.HasScriptRule(n.Config));

    public static bool UsesScripts(string definitionJson) =>
        WorkflowDefinitionParser.Parse(definitionJson).Definition is { } parsed && UsesScripts(parsed);

    public static string? Write(FrozenScripts? scripts) =>
        scripts is null ? null : JsonSerializer.Serialize(new { revision = scripts.Revision, files = Plain(scripts.Files) });

    /// <summary>Reads a version's frozen copy: <c>{ revision, files }</c>, or <c>{ revision, script }</c> as frozen before ADR 0054.</summary>
    public static FrozenScripts? Read(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var revision = root.GetProperty("revision").GetInt32();
        return root.TryGetProperty("files", out var files)
            ? new FrozenScripts(revision, ParseFiles(files))
            : new FrozenScripts(revision, [new ScriptFile(LegacyFileName, root.GetProperty("script").GetString() ?? "")]);
    }

    /// <summary>The stored form of the files: <c>[{ name, script }]</c>.</summary>
    public static string WriteFiles(IReadOnlyList<ScriptFile> files) => JsonSerializer.Serialize(Plain(files));

    public static IReadOnlyList<ScriptFile> ParseFiles(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);
        return ParseFiles(document.RootElement);
    }

    /// <summary>A fingerprint of the files (names and text, in order), for the audit.</summary>
    public static string Sha256(IReadOnlyList<ScriptFile> files) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(WriteFiles(files))));

    private static List<ScriptFile> ParseFiles(JsonElement array) =>
        [.. array.EnumerateArray().Select(f => new ScriptFile(f.GetProperty("name").GetString() ?? "", f.GetProperty("script").GetString() ?? ""))];

    private static IEnumerable<object> Plain(IReadOnlyList<ScriptFile> files) => files.Select(f => new { name = f.Name, script = f.Script });
}
