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

// Shared JavaScript functions (ADR 0051, docs/api.md#shared-javascript-functions): one library of JavaScript that every Run JavaScript rule can call.

/// <param name="Revision">0 while nothing was ever saved.</param>
/// <param name="Workflows">Workflows whose latest published version has a Run JavaScript rule.</param>
/// <param name="Outdated">Of those, the ones published with another revision: what "republish" would publish again.</param>
public sealed record ScriptLibraryDto(string Script, int Revision, DateTimeOffset? UpdatedAt, string? UpdatedBy, int Workflows, int Outdated);

/// <param name="Revision">The revision this text replaces (0 when nothing was saved yet): a save over someone else's is refused.</param>
public sealed record UpdateScriptLibraryRequest(string? Script, int? Revision);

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
        return new(row?.Script ?? "", revision, row?.UpdatedAt, row?.UpdatedBy, usage.Count, usage.Count(u => u.Revision != revision));
    }

    public async Task<Result<ScriptLibraryDto>> UpdateAsync(UpdateScriptLibraryRequest request, CancellationToken ct)
    {
        var script = request.Script ?? "";
        var errors = new Dictionary<string, string[]>();
        if (script.Length > ScriptLimits.MaxLibraryLength)
        {
            errors["script"] = [$"At most {ScriptLimits.MaxLibraryLength:N0} characters."];
        }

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

        if (row is not null && row.Script == script)
        {
            return await GetAsync(ct); // nothing changed: no new revision, no audit row
        }

        var now = clock.GetUtcNow();
        var before = row?.Script ?? "";
        if (row is null)
        {
            row = ScriptLibrary.Create(script, user.Id, now);
            db.ScriptLibraries.Add(row);
        }
        else
        {
            row.Update(script, user.Id, now);
        }

        // The text is code an administrator wrote, never run data, so the audit keeps both versions for a reviewer.
        Audit(Actions.Changed, now, new { fromRevision = current, revision = row.Revision, sha256 = ScriptLibraryFreezer.Sha256(script), from = before, to = script });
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
            var version = workflow.Republish(frozen, workflow.LatestPublished!.Commands, user.Id, now);
            db.AuditEntries.Add(AuditEntry.Record(
                WorkflowService.Actions.Published, WorkflowService.EntityType, workflow.Id.ToString(), user.Id, user.Name, now,
                JsonSerializer.Serialize(new
                {
                    versionId = version.Id, versionNumber = version.VersionNumber, contentHash = version.ContentHash,
                    scriptLibrary = new { revision, sha256 = ScriptLibraryFreezer.Sha256(current?.Script ?? "") },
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

/// <summary>The shared JavaScript functions as frozen on a workflow version (ADR 0051).</summary>
public sealed record FrozenScripts(int Revision, string Script);

/// <summary>
/// Freezes and reads the shared JavaScript functions (ADR 0051). Publishing a workflow with a Run JavaScript rule freezes the current text on the
/// version; its runs use that copy. Test runs use the current text.
/// </summary>
public static class ScriptLibraryFreezer
{
    /// <summary>The current functions; null when none were ever saved or the text is empty.</summary>
    public static async Task<FrozenScripts?> CurrentAsync(IVersoDbContext db, CancellationToken ct)
    {
        var row = await db.ScriptLibraries.AsNoTracking().Where(s => s.Id == ScriptLibrary.SingletonId)
            .Select(s => new { s.Revision, s.Script }).SingleOrDefaultAsync(ct);
        return row is null || row.Script.Trim().Length == 0 ? null : new FrozenScripts(row.Revision, row.Script);
    }

    /// <summary>What to freeze on a version of this definition: the current functions when it has a Run JavaScript rule, otherwise null.</summary>
    public static async Task<string?> FreezeAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct) =>
        UsesScripts(definition) ? Write(await CurrentAsync(db, ct)) : null;

    public static bool UsesScripts(ParsedDefinition definition) =>
        definition.Nodes.Any(n => n.Type == NodeCatalog.TransformData && DataTransformer.HasScriptRule(n.Config));

    public static bool UsesScripts(string definitionJson) =>
        WorkflowDefinitionParser.Parse(definitionJson).Definition is { } parsed && UsesScripts(parsed);

    public static string? Write(FrozenScripts? scripts) =>
        scripts is null ? null : JsonSerializer.Serialize(new { revision = scripts.Revision, script = scripts.Script });

    public static FrozenScripts? Read(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new FrozenScripts(root.GetProperty("revision").GetInt32(), root.GetProperty("script").GetString() ?? "");
    }

    public static string Sha256(string script) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
}
