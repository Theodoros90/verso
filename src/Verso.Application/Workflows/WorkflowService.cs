using Verso.Application.Configuration;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Templates;
using Verso.Domain.Audit;
using Verso.Domain.Templates;
using Verso.Domain.Workflows;

namespace Verso.Application.Workflows;

// Request and response shapes of the workflow API (docs/api.md#workflows).

public sealed record CreateWorkflowRequest(string? Key, string? Name, string? Description);

/// <summary>Body of the duplicate endpoint: the key and name of the copy.</summary>
public sealed record DuplicateWorkflowRequest(string? Key, string? Name);

public sealed record SaveWorkflowDraftRequest(JsonElement? Definition);

/// <summary>Optional body of the validate endpoint: without a definition, the saved draft is validated.</summary>
public sealed record ValidateWorkflowRequest(JsonElement? Definition);

/// <summary>A definition checked for a test run (ADR 0047): the workflow, the version it came from (draft or published), its text and its parsed form.</summary>
public sealed record TestRunDefinition(Guid WorkflowId, string WorkflowKey, Guid VersionId, string Definition, ParsedDefinition Parsed);

/// <summary>
/// What people can start by hand, one entry per input step of the latest published version (a workflow may have several of each, ADR 0095); empty for an
/// inactive workflow. <see cref="Uploads"/>: its File upload steps for signed-in staff (ADR 0023). <see cref="ManualRuns"/>: what the Run button asks for,
/// per Manual trigger. <see cref="Forms"/>: the form the Fill in form… dialog shows, per Form submission step for signed-in staff that has fields (ADR 0043).
/// </summary>
public sealed record WorkflowSummaryDto(
    Guid Id, string Key, string Name, int? LatestPublishedVersion, bool HasDraft, DateTimeOffset UpdatedAt, bool IsActive,
    IReadOnlyList<UploadInputDto> Uploads, IReadOnlyList<ManualRunDto> ManualRuns, IReadOnlyList<FormRunDto> Forms);

/// <summary>A File upload step a person can upload to: its title and its node id, sent as <c>start</c> with the upload (ADR 0095).</summary>
public sealed record UploadInputDto(string Title, string Start);

public sealed record WorkflowDto(
    Guid Id, string Key, string Name, string? Description, DateTimeOffset CreatedAt, string CreatedBy, int? LatestPublishedVersion, Guid? DraftVersionId,
    bool IsActive, string? FormatKey = null);

public sealed record WorkflowVersionSummaryDto(
    Guid VersionId, int? VersionNumber, string Status, string? ContentHash, DateTimeOffset UpdatedAt, string UpdatedBy, DateTimeOffset? PublishedAt, string? PublishedBy);

public sealed record WorkflowVersionDto(
    Guid VersionId, Guid WorkflowId, int? VersionNumber, string Status, JsonElement Definition, string? ContentHash,
    DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset UpdatedAt, string UpdatedBy, DateTimeOffset? PublishedAt, string? PublishedBy);

/// <summary>Workflow use cases: create, edit the draft, validate, publish, read. Every change is audited.</summary>
public sealed partial class WorkflowService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "Workflow";

    public static class Actions
    {
        public const string Created = "WorkflowCreated";
        public const string Duplicated = "WorkflowDuplicated";
        public const string DraftCreated = "WorkflowDraftCreated";
        public const string DraftSaved = "WorkflowDraftSaved";
        public const string Published = "WorkflowPublished";
        public const string Activated = "WorkflowActivated";
        public const string Deactivated = "WorkflowDeactivated";
        public const string FormatChanged = "WorkflowFormatChanged";
        public const string Deleted = "WorkflowDeleted";
    }

    /// <summary>A new workflow starts with just its trigger (plan §5.2), configured with the catalog defaults.</summary>
    public static readonly string InitialDefinition =
        $$"""{"nodes":[{"id":"trigger","type":"api-trigger","title":"API submission","position":{"x":0,"y":0},"config":{{NodeCatalog.Find(NodeCatalog.ApiTrigger)!.Defaults.GetRawText()}}}],"edges":[]}""";

    [GeneratedRegex("^[a-z][a-z0-9]*(-[a-z0-9]+)*$")]
    private static partial Regex KeyPattern();

    public static IReadOnlyList<NodeTypeDto> NodeTypes() => NodeCatalog.All;

    public async Task<Result<WorkflowDto>> CreateAsync(CreateWorkflowRequest request, CancellationToken ct)
    {
        var errors = ValidateIdentity(request.Key, request.Name);
        if (request.Description is { Length: > 1000 })
        {
            errors["description"] = ["At most 1000 characters."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        var name = request.Name!.Trim();
        if (await db.Workflows.AnyAsync(w => w.Key == key, ct))
        {
            return AppError.Conflict("workflow.key_taken", $"A workflow with key '{key}' already exists.");
        }

        var now = clock.GetUtcNow();
        var workflow = Workflow.Create(key, name, string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(), InitialDefinition, user.Id, now);
        db.Workflows.Add(workflow);
        Audit(Actions.Created, workflow.Id, now, new { key });
        await db.SaveChangesAsync(ct);
        return ToDto(workflow);
    }

    /// <summary>
    /// Copies a workflow into a new one with its own key and name. The copy starts as a draft holding the source's current
    /// graph (its draft if it has one, otherwise its latest published version) and is active. Description is copied;
    /// versions, runs and archive are not, and nothing is shared afterwards.
    /// </summary>
    public async Task<Result<WorkflowDto>> DuplicateAsync(Guid id, DuplicateWorkflowRequest request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } source)
        {
            return NotFound(id);
        }

        var errors = ValidateIdentity(request.Key, request.Name);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.Workflows.AnyAsync(w => w.Key == key, ct))
        {
            return AppError.Conflict("workflow.key_taken", $"A workflow with key '{key}' already exists.");
        }

        var definition = (source.Draft ?? source.LatestPublished!).Definition;
        var now = clock.GetUtcNow();
        var copy = Workflow.Create(key, request.Name!.Trim(), source.Description, definition, user.Id, now);
        db.Workflows.Add(copy);
        Audit(Actions.Duplicated, copy.Id, now, new { key, sourceId = source.Id, sourceKey = source.Key });
        await db.SaveChangesAsync(ct);
        return ToDto(copy);
    }

    internal static Dictionary<string, string[]> ValidateIdentity(string? rawKey, string? rawName)
    {
        var errors = new Dictionary<string, string[]>();
        var key = rawKey?.Trim() ?? "";
        if (key.Length is < 2 or > 48 || !KeyPattern().IsMatch(key))
        {
            errors["key"] = ["2–48 characters: lower-case letters, digits and single hyphens, starting with a letter (e.g. invoice-standard)."];
        }

        if ((rawName?.Trim() ?? "").Length is < 1 or > 200)
        {
            errors["name"] = ["1–200 characters."];
        }

        return errors;
    }

    /// <summary>The active workflows (<paramref name="inactive"/> false) or, to activate one again, the deactivated ones (true).</summary>
    public async Task<PageResult<WorkflowSummaryDto>> ListAsync(int page, int pageSize, bool inactive, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.Workflows.AsNoTracking().Where(w => w.IsActive != inactive);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderBy(w => w.Key)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(w => new
            {
                w.Id,
                w.Key,
                w.Name,
                LatestPublished = w.Versions.Where(v => v.Status == WorkflowVersionStatus.Published).Max(v => v.VersionNumber),
                HasDraft = w.Versions.Any(v => v.Status == WorkflowVersionStatus.Draft),
                UpdatedAt = w.Versions.Max(v => v.UpdatedAt),
                w.IsActive,
                // Only the latest published definition, and only when it can hold a File upload step, a Manual trigger or a Form submission step: the others never leave the database.
                StartDefinition = w.Versions
                    .Where(v => v.Status == WorkflowVersionStatus.Published)
                    .OrderByDescending(v => v.VersionNumber)
                    .Select(v => v.Definition.Contains(NodeCatalog.FileUpload) || v.Definition.Contains(NodeCatalog.ManualTrigger) || v.Definition.Contains(NodeCatalog.FormSubmission) ? v.Definition : null)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);
        return new PageResult<WorkflowSummaryDto>(
            [.. rows.Select(r => new WorkflowSummaryDto(r.Id, r.Key, r.Name, r.LatestPublished, r.HasDraft, r.UpdatedAt, r.IsActive,
                Uploads: r.IsActive && r.StartDefinition is not null ? Verso.Application.Uploads.UploadService.StaffUploads(r.StartDefinition) : [],
                ManualRuns: r.IsActive && r.StartDefinition is not null ? ManualRunStep.Read(r.StartDefinition) : [],
                Forms: r.IsActive && r.StartDefinition is not null ? FormRunStep.ReadStaff(r.StartDefinition) : []))],
            page, pageSize, total);
    }

    /// <summary>
    /// Deactivates (stops new runs and Folder input scanning, and moves the workflow to the deactivated list) or activates it
    /// again. Nothing is deleted: versions, runs, documents and audit entries stay, and the key stays taken. Editing and
    /// publishing stay possible. Repeating a change is a no-op.
    /// </summary>
    public async Task<Result<WorkflowDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        if (active ? workflow.Activate() : workflow.Deactivate())
        {
            Audit(active ? Actions.Activated : Actions.Deactivated, workflow.Id, clock.GetUtcNow(), new { key = workflow.Key });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(workflow);
    }

    /// <summary>
    /// Deletes a workflow for good (ADR 0057): only a deactivated one that never ran (no execution, test runs included) and has no input record.
    /// The database procedure decides and deletes in one transaction with the audit entry, which keeps the key, name, version counts and the
    /// published versions' content hashes (never a definition). The key can then be used again.
    /// </summary>
    public async Task<Result<bool>> DeleteAsync(Guid id, CancellationToken ct)
    {
        var workflow = await db.Workflows.AsNoTracking()
            .Where(w => w.Id == id)
            .Select(w => new
            {
                w.Key,
                w.Name,
                Published = w.Versions.Where(v => v.Status == WorkflowVersionStatus.Published).OrderBy(v => v.VersionNumber).Select(v => new { v.VersionNumber, v.ContentHash }).ToList(),
                Drafts = w.Versions.Count(v => v.Status == WorkflowVersionStatus.Draft),
            })
            .SingleOrDefaultAsync(ct);
        if (workflow is null)
        {
            return NotFound(id);
        }

        var audit = AuditEntry.Record(
            Actions.Deleted, EntityType, id.ToString(), user.Id, user.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { key = workflow.Key, name = workflow.Name, publishedVersions = workflow.Published, drafts = workflow.Drafts }),
            Activity.Current?.TraceId.ToHexString());
        return await db.DeleteNeverRunWorkflowAsync(id, audit, ct) switch
        {
            0 => true,
            2 => AppError.Conflict("workflow.delete_active", "Only a deactivated workflow can be deleted. Deactivate it first."),
            3 => AppError.Conflict("workflow.delete_has_runs", "This workflow has runs (test runs included), so it can't be deleted. It can stay deactivated."),
            4 => AppError.Conflict("workflow.delete_has_records", "Files, emails or other inputs were received for this workflow, so it can't be deleted. It can stay deactivated."),
            _ => NotFound(id),
        };
    }

    /// <summary>Chooses the format set the workflow's next published version freezes (ADR 0053); null means the default set. Published versions keep theirs.</summary>
    public async Task<Result<WorkflowDto>> SetFormatAsync(Guid id, SetFormatRequest request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        if (workflow.FormatKey != request.FormatKey) // setting the same value again is a no-op: no audit row
        {
            if (await Configuration.FormatSettingsService.ValidateChoiceAsync(db, request.FormatKey, workflow.FormatKey, ct) is { } errors)
            {
                return AppError.Validation(errors);
            }

            var from = workflow.FormatKey;
            workflow.SetFormat(request.FormatKey);
            Audit(Actions.FormatChanged, workflow.Id, clock.GetUtcNow(), new { from, to = request.FormatKey });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(workflow);
    }

    public async Task<Result<WorkflowDto>> GetAsync(Guid id, CancellationToken ct) =>
        await LoadAsync(id, ct) is { } w ? ToDto(w) : NotFound(id);

    public async Task<Result<IReadOnlyList<WorkflowVersionSummaryDto>>> ListVersionsAsync(Guid id, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        IReadOnlyList<WorkflowVersionSummaryDto> versions = [.. workflow.Versions
            .OrderBy(v => v.Status == WorkflowVersionStatus.Draft ? 0 : 1)
            .ThenByDescending(v => v.VersionNumber)
            .Select(v => new WorkflowVersionSummaryDto(v.Id, v.VersionNumber, v.Status.ToString(), v.ContentHash, v.UpdatedAt, v.UpdatedBy, v.PublishedAt, v.PublishedBy))];
        return Result.Success(versions);
    }

    public async Task<Result<Versioned<WorkflowVersionDto>>> GetVersionAsync(Guid id, Guid versionId, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        return workflow.Versions.SingleOrDefault(v => v.Id == versionId) is { } version
            ? ToVersioned(version)
            : AppError.NotFound("workflow.version_not_found", $"Version {versionId} does not belong to workflow {id}.");
    }

    public async Task<Result<Versioned<WorkflowVersionDto>>> GetDraftAsync(Guid id, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        return workflow.Draft is { } draft ? ToVersioned(draft) : NoDraft();
    }

    public async Task<Result<Versioned<WorkflowVersionDto>>> StartDraftAsync(Guid id, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        if (workflow.Draft is not null)
        {
            return AppError.Conflict("workflow.draft_exists", "This workflow already has a draft. Edit it, or publish it first.");
        }

        if (workflow.LatestPublished is null)
        {
            return AppError.Conflict("workflow.nothing_published", "There is no published version to start a draft from.");
        }

        var now = clock.GetUtcNow();
        var draft = workflow.StartDraft(user.Id, now);
        Audit(Actions.DraftCreated, workflow.Id, now, new { versionId = draft.Id, fromVersion = workflow.LatestPublished.VersionNumber });
        await db.SaveChangesAsync(ct);
        return ToVersioned(draft);
    }

    /// <summary>Saves the definition. Only its structure is checked here; graph issues don't block saving a draft.</summary>
    public async Task<Result<Versioned<WorkflowVersionDto>>> SaveDraftAsync(Guid id, string? ifMatch, SaveWorkflowDraftRequest request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        if (workflow.Draft is not { } draft)
        {
            return NoDraft();
        }

        if (ETag.Check(ifMatch, draft.RowVersion, out var expected) is { } preconditionError)
        {
            return preconditionError;
        }

        if (request.Definition is not { } definition)
        {
            return AppError.Validation(new Dictionary<string, string[]> { ["definition"] = ["Required."] });
        }

        var (_, errors) = WorkflowDefinitionParser.Parse(definition);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var now = clock.GetUtcNow();
        workflow.SaveDraft(definition.GetRawText(), user.Id, now);
        db.SetOriginalRowVersion(draft, expected);
        Audit(Actions.DraftSaved, workflow.Id, now, new { versionId = draft.Id });
        return await SaveWithConcurrencyAsync(draft, ct);
    }

    /// <summary>Validates the supplied definition (unsaved edits) or, without one, the saved draft.</summary>
    public async Task<Result<WorkflowValidationDto>> ValidateAsync(Guid id, ValidateWorkflowRequest? request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        ParsedDefinition? parsed;
        IReadOnlyDictionary<string, string[]> errors;
        if (request?.Definition is { } supplied)
        {
            (parsed, errors) = WorkflowDefinitionParser.Parse(supplied);
        }
        else if (workflow.Draft is { } draft)
        {
            (parsed, errors) = WorkflowDefinitionParser.Parse(draft.Definition);
        }
        else
        {
            return NoDraft();
        }

        if (parsed is null)
        {
            return AppError.Validation(errors);
        }

        return await ValidateGraphAsync(parsed, ct);
    }

    /// <summary>
    /// The definition a test run runs (ADR 0047): the supplied one (unsaved edits), else the saved draft, else the latest published version. It must pass
    /// validation as for publishing: with an error the answer is 409 <c>workflow.invalid</c> with the issues, so nothing runs that couldn't be published.
    /// </summary>
    public async Task<Result<TestRunDefinition>> TestDefinitionAsync(Guid id, JsonElement? supplied, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        var source = workflow.Draft ?? workflow.LatestPublished;
        if (source is null)
        {
            return NoDraft();
        }

        var text = supplied is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } given ? given.GetRawText() : source.Definition;
        var (parsed, structure) = WorkflowDefinitionParser.Parse(text);
        if (parsed is null)
        {
            return AppError.Validation(structure);
        }

        var validation = await ValidateGraphAsync(parsed, ct);
        if (!validation.Valid)
        {
            return new AppError(ErrorKind.Conflict, "workflow.invalid",
                $"The workflow has {validation.Issues.Count(i => i.Severity == GraphValidator.Error)} error(s), so it can't be tested. Fix them and try again.",
                Extensions: new Dictionary<string, object?> { ["issues"] = validation.Issues });
        }

        return new TestRunDefinition(workflow.Id, workflow.Key, source.Id, text, parsed);
    }

    public async Task<Result<Versioned<WorkflowVersionDto>>> PublishAsync(Guid id, string? ifMatch, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } workflow)
        {
            return NotFound(id);
        }

        if (workflow.Draft is not { } draft)
        {
            return NoDraft();
        }

        if (ETag.Check(ifMatch, draft.RowVersion, out var expected) is { } preconditionError)
        {
            return preconditionError;
        }

        var (parsed, structure) = WorkflowDefinitionParser.Parse(draft.Definition);
        var validation = parsed is null ? null : await ValidateGraphAsync(parsed, ct);
        if (parsed is null || !validation!.Valid)
        {
            var issues = validation?.Issues ?? [.. structure.Select(e => new WorkflowIssueDto(GraphValidator.Error, "definition.invalid", $"{e.Key}: {e.Value[0]}"))];
            return new AppError(ErrorKind.Conflict, "workflow.invalid",
                $"The workflow has {issues.Count(i => i.Severity == GraphValidator.Error)} error(s) and can't be published. Fix them and try again.",
                Extensions: new Dictionary<string, object?> { ["issues"] = issues });
        }

        // Paths typed into Folder input steps are recorded (and audited) so the Worker can resolve them; same save as the publish.
        await new Ingestion.FolderPathRegistry(db, user, clock).RegisterAsync(
            parsed.Nodes.Where(n => n.Type == NodeCatalog.FolderInput).SelectMany(n => Ingestion.FolderInputSettings.TypedPaths(n.Config)), ct);

        var now = clock.GetUtcNow();
        // The format its workflow chose (the default set when none), as it is now, is frozen on the version (ADR 0049, 0053): file names, email text and other text its runs write.
        var formats = await Configuration.FormatSettingsService.ResolveAsync(db, workflow.FormatKey, ct);
        // With a Run JavaScript rule, the shared JavaScript functions in force now are frozen on it too (ADR 0051).
        var frozenScripts = await ScriptLibraryFreezer.FreezeAsync(db, parsed, ct);
        // With Run command steps, the shared database commands they name are frozen on it as they are now (ADR 0052).
        var frozenCommands = await DatabaseCommandFreezer.CurrentAsync(db, parsed, ct);
        // With Generate Excel steps that fill a template, the current file of each template (ADR 0078).
        var frozenExcel = await ExcelTemplateFreezer.CurrentAsync(db, parsed, ct);
        var published = workflow.Publish(CanonicalJson.Sha256Hex(draft.Definition), user.Id, now, formats.ToJson(), frozenScripts, DatabaseCommandFreezer.Write(frozenCommands), ExcelTemplateFreezer.Write(frozenExcel));
        db.SetOriginalRowVersion(draft, expected);
        // The SQL text and connection key of each Query database step are audited (ADR 0019); parameter values never exist at design time and data paths are left out.
        var databaseQueries = parsed.Nodes.Where(n => n.Type == NodeCatalog.QueryDatabase)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                sql = n.Config.TryGetProperty("sql", out var sql) && sql.ValueKind == JsonValueKind.String ? sql.GetString() : null,
            })
            .ToList();
        // Likewise for Write to database steps: the statement and connection key only, never a parameter path or value.
        var databaseWrites = parsed.Nodes.Where(n => n.Type == NodeCatalog.WriteDatabase)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                sql = n.Config.TryGetProperty("sql", out var sql) && sql.ValueKind == JsonValueKind.String ? sql.GetString() : null,
            })
            .ToList();
        // Call stored procedure steps (ADR 0039): which procedure on which connection, and whether it reads or changes data; never a parameter path or value.
        var storedProcedures = parsed.Nodes.Where(n => n.Type == NodeCatalog.CallProcedure)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                procedure = n.Config.TryGetProperty("procedure", out var procedure) && procedure.ValueKind == JsonValueKind.String ? procedure.GetString()?.Trim() : null,
                effect = Executions.StoredProcedureStep.Effect(n.Config),
            })
            .ToList();
        // JavaScript rules of Transform data steps (ADR 0048): the target and the script text, so a reviewer can read every script a published version runs.
        var scripts = parsed.Nodes.Where(n => n.Type == NodeCatalog.TransformData && n.Config.TryGetProperty("rules", out var r) && r.ValueKind == JsonValueKind.Array)
            .SelectMany(n => n.Config.GetProperty("rules").EnumerateArray()
                .Select((rule, index) => (rule, index))
                .Where(x => x.rule.ValueKind == JsonValueKind.Object && x.rule.TryGetProperty("operation", out var op) && op.ValueKind == JsonValueKind.String && op.GetString() == Executions.DataTransformer.Script)
                .Select(x => new
                {
                    nodeId = n.Id,
                    rule = x.index + 1,
                    target = x.rule.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String ? target.GetString() : null,
                    script = x.rule.TryGetProperty("script", out var script) && script.ValueKind == JsonValueKind.String ? script.GetString() : null,
                }))
            .ToList();
        // Fetch from API steps: the connection key, the path template and the query parameter NAMES; the data paths that supply values are left out.
        var apiFetches = parsed.Nodes.Where(n => n.Type == NodeCatalog.FetchApi)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                path = n.Config.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null,
                queryNames = Executions.ApiFetchStep.ParseQuery(n.Config.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.String ? query.GetString() : null)
                    .Items.Select(i => i.Name).ToList(),
            })
            .ToList();
        // Lookup / enrich steps with a source (ADR 0032): the connection and the SELECT Verso will run, or the path template it will GET; never the key's data path.
        var lookups = parsed.Nodes.Where(n => n.Type == NodeCatalog.LookupEnrich && Executions.LookupEnrichStep.Source(n.Config) != Executions.LookupEnrichStep.SourceNone)
            .Select(n =>
            {
                string Text(string name) => n.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
                var source = Executions.LookupEnrichStep.Source(n.Config);
                if (source == Executions.LookupEnrichStep.SourceSharePoint)
                {
                    var s = SharePoint.SharePointLookupSettings.Parse(n.Config);
                    return new { nodeId = n.Id, source, connection = s.Connection, site = s.Site, list = s.List, matchColumn = s.MatchColumn, columns = s.ColumnList };
                }

                return source == Executions.LookupEnrichStep.SourceDatabase
                    ? (object)new
                    {
                        nodeId = n.Id, source, connection = Text("databaseConnection"),
                        sql = Executions.LookupEnrichStep.BuildSql(Text("table"), Text("matchColumn"), Executions.LookupEnrichStep.ParseColumns(Text("columns")).Columns),
                    }
                    : new { nodeId = n.Id, source, connection = Text("apiConnection"), path = Text("path") };
            })
            .ToList();
        // Real Deduplicate steps (ADR 0033): which key field each remembers, how widely and how long (a fingerprint of the value, never the value).
        var deduplications = parsed.Nodes.Where(n => n.Type == NodeCatalog.Deduplicate && Executions.DeduplicateStep.Mode(n.Config) == Executions.DeduplicateStep.ModeReal)
            .Select(n =>
            {
                string Text(string name) => n.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
                return new { nodeId = n.Id, key = Text("key"), scope = Text("scope"), retention = Text("retention") };
            })
            .ToList();
        // The provider of each AI connection the AI steps name (ADR 0087); none for an API connection of the older setup.
        var aiKeys = parsed.Nodes.Where(n => n.Type is NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiDraft or NodeCatalog.AiPrompt or NodeCatalog.AiCheck or NodeCatalog.RedactData)
            .Select(n => n.Config.TryGetProperty("connection", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null).Where(k => k is not null).Distinct().ToList();
        var aiProviders = aiKeys.Count == 0 ? [] : await db.AiConnections.AsNoTracking().Where(c => aiKeys.Contains(c.Key)).ToDictionaryAsync(c => c.Key, c => c.Provider, StringComparer.OrdinalIgnoreCase, ct);
        string? ProviderOf(WorkflowNode n) => n.Config.TryGetProperty("connection", out var c) && c.ValueKind == JsonValueKind.String ? aiProviders.GetValueOrDefault(c.GetString()!) : null;
        // Extract fields steps (ADR 0027): which model server and model will read which run's document, and the field NAMES asked for.
        var aiExtractions = parsed.Nodes.Where(n => n.Type == NodeCatalog.AiExtract)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                provider = ProviderOf(n),
                model = n.Config.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null,
                source = n.Config.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null,
                fields = Executions.ExtractFieldsStep.ParseFields(n.Config.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.String ? fields.GetString() : null)
                    .Items.Select(f => f.Name).ToList(),
                // ADR 0090: whether pictures of scanned pages go to the model too (a step without the setting: text only).
                reading = n.Config.TryGetProperty("reading", out var reading) && reading.ValueKind == JsonValueKind.String ? reading.GetString() : Executions.ExtractFieldsStep.ReadingText,
                // ADR 0068: when a scanned document goes to review (a step without the setting: always).
                ocrReview = n.Config.TryGetProperty("ocrReview", out var ocrReview) && ocrReview.ValueKind == JsonValueKind.String ? ocrReview.GetString() : Executions.ExtractFieldsStep.OcrReviewAlways,
            })
            .ToList();
        // Classify document steps (ADR 0028): which model server and model will sort which run's document, and the category NAMES (its outputs).
        var aiClassifications = parsed.Nodes.Where(n => n.Type == NodeCatalog.AiClassify)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                provider = ProviderOf(n),
                model = n.Config.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null,
                source = n.Config.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null,
                categories = Executions.ClassifyDocumentStep.ParseCategories(n.Config.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.String ? categories.GetString() : null)
                    .Items.Select(i => i.Key).ToList(),
            })
            .ToList();
        // Draft text steps (ADR 0030): which model server and model will write from which facts, and the author's instructions (no data value exists at design time).
        var aiDrafts = parsed.Nodes.Where(n => n.Type == NodeCatalog.AiDraft)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                provider = ProviderOf(n),
                model = n.Config.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null,
                instructions = n.Config.TryGetProperty("instructions", out var instructions) && instructions.ValueKind == JsonValueKind.String ? instructions.GetString() : null,
                facts = Executions.DraftTextStep.ParseFacts(n.Config.TryGetProperty("facts", out var facts) && facts.ValueKind == JsonValueKind.String ? facts.GetString() : null)
                    .Items.Select(f => new { name = f.Name, path = f.Path }).ToList(),
            })
            .ToList();
        // Run AI prompt steps (ADR 0089): the prompt, which data paths and document the model may see, the answer's fields, and whether a person reviews it.
        var aiPrompts = parsed.Nodes.Where(n => n.Type == NodeCatalog.AiPrompt)
            .Select(n =>
            {
                string Text(string name) => n.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                return new
                {
                    nodeId = n.Id, connection = Text("connection"), provider = ProviderOf(n), model = Text("model"), prompt = Text("prompt"),
                    paths = Executions.AiPromptStep.ParsePrompt(Text("prompt")).Paths, source = Text("source"),
                    answer = Executions.AiPromptStep.ParseAnswer(Text("answer")).Items.Select(f => new { name = f.Name, type = f.Type }).ToList(), review = Text("review"),
                };
            })
            .ToList();
        // Check data with AI steps (ADR 0091): which data paths the model may see, what it looks for, the exact rules and the author's notes.
        var aiChecks = parsed.Nodes.Where(n => n.Type == NodeCatalog.AiCheck)
            .Select(n =>
            {
                string Text(string name) => n.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                return new
                {
                    nodeId = n.Id, connection = Text("connection"), provider = ProviderOf(n), model = Text("model"), paths = Executions.AiCheckStep.Paths(n.Config),
                    rules = Executions.DataRules.Parse(Text("rules")).Rules.Select(r => r.Text).ToList(), looksFor = Executions.AiCheckStep.Kinds(n.Config), instructions = Text("instructions"),
                };
            })
            .ToList();
        // Redact data steps (ADR 0094): which data paths are masked, by which rules, and which model inside the bank may read them. Never a value.
        var redactions = parsed.Nodes.Where(n => n.Type == NodeCatalog.RedactData)
            .Select(n =>
            {
                string Text(string name) => n.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                var model = Executions.RedactDataStep.UsesModel(n.Config);
                return new
                {
                    nodeId = n.Id, paths = Executions.RedactDataStep.ParseValues(Text("values")).Items.Select(i => i.Path).ToList(), known = Executions.RedactDataStep.Known(n.Config),
                    finds = Executions.RedactDataStep.Finds(n.Config), patterns = Executions.RedactDataStep.ParsePatterns(Text("patterns")).Items.Select(p => new { label = p.Label, pattern = p.Pattern }).ToList(),
                    style = Text("style"), connection = model ? Text("connection") : null, provider = model ? ProviderOf(n) : null, model = model ? Text("model") : null,
                    review = model ? Text("review") : null, instructions = model ? Text("instructions") : null,
                };
            })
            .ToList();
        // Create form link steps (ADR 0071): which customer form a workflow sends links to, for how long, and which data paths it carries.
        var formLinks = parsed.Nodes.Where(n => n.Type == NodeCatalog.CreateFormLink)
            .Select(n => new
            {
                nodeId = n.Id,
                workflow = Forms.CreateFormLinkStep.Setting(n.Config, "workflow"),
                expiresDays = Forms.CreateFormLinkStep.ExpiresDays(n.Config),
                carry = Forms.CreateFormLinkStep.ParseCarry(Forms.CreateFormLinkStep.Setting(n.Config, "carry")).Items.Select(c => new { name = c.Name, path = c.Path }).ToList(),
            })
            .ToList();
        // Send SMS steps: the connection key and the number and text TEMPLATES (placeholders and fixed words); a data value never exists at design time.
        var smsSends = parsed.Nodes.Where(n => n.Type == NodeCatalog.SendSms)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = n.Config.TryGetProperty("connection", out var connection) && connection.ValueKind == JsonValueKind.String ? connection.GetString() : null,
                to = n.Config.TryGetProperty("to", out var to) && to.ValueKind == JsonValueKind.String ? to.GetString() : null,
                text = n.Config.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null,
            })
            .ToList();
        // Upload to SFTP steps with a connection (ADR 0040): which server and folder a workflow writes to, the file-name TEMPLATE and whether it overwrites.
        var sftpUploads = parsed.Nodes.Where(n => n.Type == NodeCatalog.UploadSftp && Executions.UploadSftpStep.IsReal(n.Config))
            .Select(n => new
            {
                nodeId = n.Id,
                connection = Executions.UploadSftpStep.Connection(n.Config),
                folder = Executions.UploadSftpStep.Text(n.Config, "folder"),
                fileName = Executions.UploadSftpStep.Text(n.Config, "fileName"),
                ifExists = Executions.UploadSftpStep.Overwrite(n.Config) ? Executions.UploadSftpStep.IfExistsOverwrite : Executions.UploadSftpStep.IfExistsFail,
            })
            .ToList();
        // Print document steps (ADR 0084): which printer a workflow prints on, and how.
        var printDocuments = parsed.Nodes.Where(n => n.Type == NodeCatalog.PrintDocument)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = Executions.PrintDocumentStep.Connection(n.Config),
                copies = Executions.PrintDocumentStep.Copies(n.Config),
                sides = Executions.PrintDocumentStep.Side(n.Config),
                paper = Executions.PrintDocumentStep.Paper(n.Config),
                tray = Executions.PrintDocumentStep.Tray(n.Config),
                color = Executions.PrintDocumentStep.Color(n.Config),
                waitFor = Executions.PrintDocumentStep.WaitFor(n.Config),
            })
            .ToList();
        // Upload to FTPS steps (ADR 0080): the same facts as for SFTP uploads.
        var ftpsUploads = parsed.Nodes.Where(n => n.Type == NodeCatalog.UploadFtps)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = Executions.UploadSftpStep.Connection(n.Config),
                folder = Executions.UploadSftpStep.Text(n.Config, "folder"),
                fileName = Executions.UploadSftpStep.Text(n.Config, "fileName"),
                ifExists = Executions.UploadSftpStep.Overwrite(n.Config) ? Executions.UploadSftpStep.IfExistsOverwrite : Executions.UploadSftpStep.IfExistsFail,
            })
            .ToList();
        // Write metadata file steps (ADR 0046): where a workflow writes run data to, the file-name TEMPLATE, the format and the file TEMPLATE (structure and field paths, no values).
        var metadataFiles = parsed.Nodes.Where(n => n.Type == NodeCatalog.WriteMetadata)
            .Select(n => new
            {
                nodeId = n.Id,
                target = Executions.MetadataFileStep.Target(n.Config),
                connection = Executions.MetadataFileStep.Text(n.Config, "connection"),
                location = Executions.MetadataFileStep.Text(n.Config, "location"),
                folder = Executions.MetadataFileStep.Text(n.Config, "folder"),
                fileName = Executions.MetadataFileStep.Text(n.Config, "fileName"),
                ifExists = Executions.MetadataFileStep.Overwrite(n.Config) ? Executions.UploadSftpStep.IfExistsOverwrite : Executions.UploadSftpStep.IfExistsFail,
                format = Executions.MetadataFileStep.Format(n.Config),
                separator = Executions.MetadataFileStep.Format(n.Config) == Executions.MetadataFileStep.FormatCsv ? Executions.MetadataFileStep.Text(n.Config, "separator") is { Length: > 0 } s ? s : "," : null,
                template = Executions.MetadataFileStep.Template(n.Config), // the chosen format's template (addendum 1; older entries hold it as "xml")
            })
            .ToList();
        // Folder output steps (ADR 0059): which location and sub-folder a workflow saves documents to, the file-name TEMPLATE and whether it overwrites.
        var folderOutputs = parsed.Nodes.Where(n => n.Type == NodeCatalog.FolderOutput)
            .Select(n => new
            {
                nodeId = n.Id,
                location = Executions.FolderOutputStep.Location(n.Config),
                folder = Executions.FolderOutputStep.SubFolder(n.Config),
                fileName = Executions.FolderOutputStep.Text(n.Config, "fileName"),
                ifExists = Executions.FolderOutputStep.Overwrite(n.Config) ? Executions.UploadSftpStep.IfExistsOverwrite : Executions.UploadSftpStep.IfExistsFail,
            })
            .ToList();
        // Generate Excel and Add rows to Excel steps (ADR 0065): where each workbook goes and which list and columns fill it. Settings only, never a value.
        var excelSheets = parsed.Nodes.Where(n => n.Type is NodeCatalog.GenerateExcel or NodeCatalog.AppendExcel)
            .Select(n => new
            {
                nodeId = n.Id,
                step = n.Type,
                location = n.Type == NodeCatalog.AppendExcel ? Executions.AppendExcelStep.Location(n.Config) : null,
                folder = n.Type == NodeCatalog.AppendExcel ? Executions.AppendExcelStep.SubFolder(n.Config) : null,
                fileName = Executions.AppendExcelStep.Text(n.Config, "fileName"),
                ifMissing = n.Type == NodeCatalog.AppendExcel ? (Executions.AppendExcelStep.CreateWhenMissing(n.Config) ? Executions.AppendExcelStep.IfMissingCreate : Executions.AppendExcelStep.IfMissingFail) : null,
                list = UsesTemplate(n) ? null : Executions.GenerateExcelStep.List(n.Config),
                columns = UsesTemplate(n) ? null : Executions.GenerateExcelStep.Columns(n.Config),
                template = UsesTemplate(n) && frozenExcel.TryGetValue(Executions.GenerateExcelStep.Template(n.Config), out var file)
                    ? new { key = Executions.GenerateExcelStep.Template(n.Config), revision = file.Revision, sha256 = file.Sha256 } : null,
            })
            .ToList();
        static bool UsesTemplate(WorkflowNode n) => n.Type == NodeCatalog.GenerateExcel && Executions.GenerateExcelStep.FromTemplate(n.Config);
        // Generate XML steps (ADR 0073): the template (structure and data paths, no values) and, when a schema is set, its SHA-256 and size (not its text).
        var xmlDocuments = parsed.Nodes.Where(n => n.Type == NodeCatalog.GenerateXml)
            .Select(n =>
            {
                var schema = Executions.GenerateXmlStep.Schema(n.Config).Trim();
                return new
                {
                    nodeId = n.Id,
                    template = Executions.GenerateXmlStep.Template(n.Config),
                    fileName = Executions.GenerateXmlStep.Text(n.Config, "fileName"),
                    schemaSha256 = schema.Length > 0 ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(schema))) : null,
                    schemaLength = schema.Length > 0 ? schema.Length : (int?)null,
                };
            })
            .ToList();
        // Generate text steps (ADR 0076): the template (structure and data paths, no values), the line ends, the record length and the encoding.
        var textFiles = parsed.Nodes.Where(n => n.Type == NodeCatalog.GenerateText)
            .Select(n => new
            {
                nodeId = n.Id,
                template = Executions.GenerateTextStep.Template(n.Config),
                lineEnd = Executions.GenerateTextStep.LineEndKey(n.Config),
                recordLength = Executions.GenerateTextStep.RecordLength(n.Config),
                encoding = Executions.GenerateTextStep.EncodingKey(n.Config),
                fileName = Executions.GenerateTextStep.Text(n.Config, "fileName"),
            })
            .ToList();
        // Generate CSV steps (ADR 0075): the list and the column lines (data paths, no values), the form of the file and whether formulas are neutralised.
        var csvFiles = parsed.Nodes.Where(n => n.Type == NodeCatalog.GenerateCsv)
            .Select(n => new
            {
                nodeId = n.Id,
                list = Executions.GenerateCsvStep.List(n.Config),
                columns = Executions.GenerateCsvStep.Columns(n.Config),
                separator = Executions.GenerateCsvStep.SeparatorKey(n.Config),
                @decimal = Executions.GenerateCsvStep.DecimalKey(n.Config),
                encoding = Executions.GenerateCsvStep.EncodingKey(n.Config),
                formulas = Executions.GenerateCsvStep.FormulasKey(n.Config),
                fileName = Executions.GenerateCsvStep.Text(n.Config, "fileName"),
            })
            .ToList();
        // Generate JSON steps (ADR 0074): the mode, the template or data path (structure and data paths, no values) and, when a schema is set, its SHA-256 and size.
        var jsonDocuments = parsed.Nodes.Where(n => n.Type == NodeCatalog.GenerateJson)
            .Select(n =>
            {
                var schema = Executions.GenerateJsonStep.Schema(n.Config).Trim();
                var mode = Executions.GenerateJsonStep.Mode(n.Config);
                return new
                {
                    nodeId = n.Id,
                    mode,
                    template = mode == Executions.GenerateJsonStep.ModeTemplate ? Executions.GenerateJsonStep.Template(n.Config) : null,
                    dataPath = mode == Executions.GenerateJsonStep.ModeData ? Executions.GenerateJsonStep.DataPathOf(n.Config) : null,
                    fileName = Executions.GenerateJsonStep.Text(n.Config, "fileName"),
                    schemaSha256 = schema.Length > 0 ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(schema))) : null,
                    schemaLength = schema.Length > 0 ? schema.Length : (int?)null,
                };
            })
            .ToList();
        // Protect PDF steps (ADR 0056): how each password is made. Only the TEMPLATE of a data password, never a value or a generated password.
        var pdfSeals = parsed.Nodes.Where(n => n.Type == NodeCatalog.SealPdf)
            .Select(n => new { nodeId = n.Id, seal = Executions.SealPdfStep.Seal(n.Config), reason = Executions.SealPdfStep.Reason(n.Config) })
            .ToList();
        var pdfProtections = parsed.Nodes.Where(n => n.Type == NodeCatalog.ProtectPdf)
            .Select(n =>
            {
                var generated = Executions.ProtectPdfStep.Mode(n.Config) == Executions.ProtectPdfStep.Generated;
                return new
                {
                    nodeId = n.Id,
                    password = Executions.ProtectPdfStep.Mode(n.Config),
                    length = generated ? (int?)Executions.ProtectPdfStep.Length(n.Config) : null,
                    passwordTemplate = generated ? null : Executions.ProtectPdfStep.Text(n.Config, "passwordTemplate"),
                    allowPrint = Executions.ProtectPdfStep.AllowPrint(n.Config),
                    allowCopy = Executions.ProtectPdfStep.AllowCopy(n.Config),
                };
            })
            .ToList();
        // SFTP folder inputs with a connection (ADR 0044): which server and folder the Worker will read on its own, and where files move.
        var sftpReads = parsed.Nodes.Where(n => n.Type == NodeCatalog.SftpFolder)
            .Select(n => Sftp.SftpInputSettings.Parse(n.Config) is { } s
                ? new { nodeId = n.Id, connection = s.Connection, folder = s.Folder, pattern = s.Pattern, processedFolder = s.ProcessedFolder, failedFolder = s.FailedFolder }
                : null)
            .OfType<object>()
            .ToList();
        // FTPS folder inputs (ADR 0064): the same record for FTPS servers.
        var ftpsReads = parsed.Nodes.Where(n => n.Type == NodeCatalog.FtpsFolder)
            .Select(n => Sftp.SftpInputSettings.Parse(n.Config) is { } s
                ? new { nodeId = n.Id, connection = s.Connection, folder = s.Folder, pattern = s.Pattern, processedFolder = s.ProcessedFolder, failedFolder = s.FailedFolder }
                : null)
            .OfType<object>()
            .ToList();
        // SharePoint folder and list inputs and Get SharePoint file steps (ADR 0097): what a workflow reads, through which connection, and what it does with old and changed files.
        var sharePointReads = parsed.Nodes.Where(n => n.Type == NodeCatalog.SharePointFolder)
            .Select(n => (Node: n, Settings: SharePoint.SharePointInputSettings.Parse(n.Config)))
            .Select(s => (object)new
            {
                nodeId = s.Node.Id, connection = s.Settings.Connection, site = s.Settings.Site, library = s.Settings.Library, folder = s.Settings.Folder,
                pattern = s.Settings.Pattern, accept = s.Settings.Accept, runExisting = s.Settings.RunExisting, runChanged = s.Settings.RunChanged,
            })
            .Concat(parsed.Nodes.Where(n => n.Type == NodeCatalog.GetSharePointFile) // the files its Get SharePoint file steps fetch: the path template, never a value
                .Select(n => (Node: n, Settings: SharePoint.SharePointFileSettings.Parse(n.Config)))
                .Select(s => (object)new
                {
                    nodeId = s.Node.Id, connection = s.Settings.Connection, site = s.Settings.Site, library = s.Settings.Library, path = s.Settings.Path,
                    accept = s.Settings.Accept, maxSize = s.Settings.MaxSize,
                }))
            .Concat(parsed.Nodes.Where(n => n.Type == NodeCatalog.SharePointList)
                .Select(n => (Node: n, Settings: SharePoint.SharePointListSettings.Parse(n.Config)))
                .Select(s => (object)new
                {
                    nodeId = s.Node.Id, connection = s.Settings.Connection, site = s.Settings.Site, list = s.Settings.List,
                    columns = SharePoint.SharePointListRules.ParseColumns(s.Settings.Columns).Columns, filter = SharePoint.SharePointListRules.Filter(s.Settings.Conditions),
                    runExisting = s.Settings.RunExisting, cron = s.Settings.Cron, tz = s.Settings.TimeZone,
                }))
            .ToList();
        // Azure Blob inputs and Get Azure Blob file steps (ADR 0098): which folder a workflow reads, through which connection, and what it does with old and replaced files.
        var azureBlobReads = parsed.Nodes.Where(n => n.Type == NodeCatalog.AzureBlobFolder)
            .Select(n => (Node: n, Settings: AzureBlob.AzureBlobInputSettings.Parse(n.Config)))
            .Select(s => (object)new
            {
                nodeId = s.Node.Id, connection = s.Settings.Connection, container = s.Settings.Container, folder = s.Settings.Folder, subfolders = s.Settings.Subfolders,
                pattern = s.Settings.Pattern, accept = s.Settings.Accept, runExisting = s.Settings.RunExisting, runChanged = s.Settings.RunChanged,
            })
            .Concat(parsed.Nodes.Where(n => n.Type == NodeCatalog.GetAzureBlobFile) // the path template, never a value
                .Select(n => (Node: n, Settings: AzureBlob.AzureBlobFileSettings.Parse(n.Config)))
                .Select(s => (object)new
                {
                    nodeId = s.Node.Id, connection = s.Settings.Connection, container = s.Settings.Container, path = s.Settings.Path, accept = s.Settings.Accept, maxSize = s.Settings.MaxSize,
                }))
            .ToList();
        // Amazon S3 inputs and Get S3 file steps (ADR 0099): which folder a workflow reads, through which connection, and what it does with old and replaced files.
        var s3Reads = parsed.Nodes.Where(n => n.Type == NodeCatalog.S3Folder)
            .Select(n => (Node: n, Settings: S3.S3InputSettings.Parse(n.Config)))
            .Select(s => (object)new
            {
                nodeId = s.Node.Id, connection = s.Settings.Connection, bucket = s.Settings.Container, folder = s.Settings.Folder, subfolders = s.Settings.Subfolders,
                pattern = s.Settings.Pattern, accept = s.Settings.Accept, runExisting = s.Settings.RunExisting, runChanged = s.Settings.RunChanged,
            })
            .Concat(parsed.Nodes.Where(n => n.Type == NodeCatalog.GetS3File) // the path template, never a value
                .Select(n => (Node: n, Settings: S3.S3FileSettings.Parse(n.Config)))
                .Select(s => (object)new
                {
                    nodeId = s.Node.Id, connection = s.Settings.Connection, bucket = s.Settings.Bucket, path = s.Settings.Path, accept = s.Settings.Accept, maxSize = s.Settings.MaxSize,
                }))
            .ToList();
        // Inputs that unpack archives (ADR 0072 and addendum 1): Folder / SFTP / FTPS inputs set to unpack, with their formats; File upload and Email inbox steps
        // that accept ZIP, 7Z or RAR, with the archive types they accept.
        var zipInputs = parsed.Nodes
            .Select(n => n.Type switch
            {
                NodeCatalog.FolderInput or NodeCatalog.SftpFolder or NodeCatalog.FtpsFolder when Ingestion.ZipSettings.Parse(n.Config) is { Unpack: true } z =>
                    (object)new { nodeId = n.Id, type = n.Type, badEntries = z.SkipBadEntries ? Ingestion.ZipSettings.BadEntriesSkip : Ingestion.ZipSettings.BadEntriesRefuse, formats = z.FormatCodes },
                NodeCatalog.FileUpload when ArchiveCodes(ConfigText(n.Config, "accept")) is { Length: > 0 } uploadFormats =>
                    new { nodeId = n.Id, type = n.Type, badEntries = Ingestion.ZipSettings.Parse(n.Config).SkipBadEntries ? Ingestion.ZipSettings.BadEntriesSkip : Ingestion.ZipSettings.BadEntriesRefuse, formats = uploadFormats },
                NodeCatalog.EmailInbox when ArchiveCodes(ConfigText(n.Config, "accept")) is { Length: > 0 } mailFormats =>
                    new { nodeId = n.Id, type = n.Type, badEntries = Ingestion.ZipSettings.BadEntriesSkip, formats = mailFormats },
                _ => null,
            })
            .OfType<object>()
            .ToList();
        // Deliver via API steps with a connection (ADR 0041): where a workflow posts, the path TEMPLATE, what it sends and where an answer goes.
        var apiDeliveries = parsed.Nodes.Where(n => n.Type == NodeCatalog.DeliverApi && Executions.DeliverApiStep.IsReal(n.Config))
            .Select(n => new
            {
                nodeId = n.Id,
                connection = Executions.DeliverApiStep.Connection(n.Config),
                path = Executions.DeliverApiStep.Text(n.Config, "path"),
                method = Executions.DeliverApiStep.Method(n.Config),
                body = Executions.DeliverApiStep.Body(n.Config),
                json = Executions.DeliverApiStep.Body(n.Config) == Executions.DeliverApiStep.BodyJson ? Executions.DeliverApiStep.Text(n.Config, "json") : null,
                formFields = Executions.DeliverApiStep.Body(n.Config) == Executions.DeliverApiStep.BodyForm ? Executions.DeliverApiStep.Text(n.Config, "formFields") : null,
                filePart = Executions.DeliverApiStep.Body(n.Config) == Executions.DeliverApiStep.BodyForm ? Executions.DeliverApiStep.FilePart(n.Config) : null,
                dataPath = Executions.DeliverApiStep.Text(n.Config, "dataPath"),
                resultName = Executions.DeliverApiStep.Text(n.Config, "resultName"),
            })
            .ToList();
        // Call SOAP service steps (ADR 0082): the service, the operation, the author's claim about it, and the request TEMPLATES; never a value.
        var soapCalls = parsed.Nodes.Where(n => n.Type == NodeCatalog.CallSoap)
            .Select(n => new
            {
                nodeId = n.Id,
                connection = Executions.CallSoapStep.Text(n.Config, "connection"),
                path = Executions.CallSoapStep.Text(n.Config, "path"),
                version = Executions.CallSoapStep.Version(n.Config),
                action = Executions.CallSoapStep.Text(n.Config, "action"),
                effect = Executions.CallSoapStep.ChangesData(n.Config) ? Executions.CallSoapStep.Changes : Executions.CallSoapStep.Reads,
                body = Executions.CallSoapStep.Text(n.Config, "body"),
                header = Executions.CallSoapStep.Text(n.Config, "header"),
                values = Executions.CallSoapStep.Text(n.Config, "values"),
            })
            .ToList();
        // Request e-signature steps with a connection (ADR 0042): which DocuSign connection, the signer TEMPLATES (never values), order, expiry and anchor.
        var signatureRequests = parsed.Nodes.Where(n => n.Type == NodeCatalog.RequestSignature && Executions.RequestSignatureStep.IsReal(n.Config))
            .Select(n => new
            {
                nodeId = n.Id,
                connection = Executions.RequestSignatureStep.Connection(n.Config),
                recipients = Executions.RequestSignatureStep.Text(n.Config, "recipients"),
                order = Executions.RequestSignatureStep.Order(n.Config),
                expiresInDays = Executions.RequestSignatureStep.ExpireDays(n.Config),
                anchor = Executions.RequestSignatureStep.Text(n.Config, "anchor").Trim(),
            })
            .ToList();
        // Email inbox steps with a mailbox connection (ADR 0024): which mailbox and folder a workflow reads, its filters and what happens to a read email.
        string? MailText(Workflows.WorkflowNode n, string name) => n.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var mailboxReads = parsed.Nodes.Where(n => n.Type == NodeCatalog.EmailInbox && MailText(n, "connection") is { Length: > 0 })
            .Select(n => new
            {
                nodeId = n.Id,
                connection = MailText(n, "connection"),
                folder = MailText(n, "folder"),
                senders = MailText(n, "senders"),
                subjectContains = MailText(n, "subjectContains"),
                afterProcessing = MailText(n, "afterProcessing") ?? "move",
            })
            .ToList();
        // Database query inputs with a connection (ADR 0025): what the Worker will read on its own, and when.
        var databasePolls = parsed.Nodes
            .Where(n => n.Type == NodeCatalog.DatabaseQuery)
            .Select(n => (Node: n, Settings: Ingestion.DatabaseInputSettings.Parse(n.Config)))
            .Where(p => p.Settings is not null)
            .Select(p => new { nodeId = p.Node.Id, connection = p.Settings!.Connection, sql = p.Settings.Sql, keyColumn = p.Settings.KeyColumn, cron = p.Settings.Cron, tz = p.Settings.TimeZone })
            .ToList();
        // ERP connectors with a connection (ADR 0096): what the Worker will ask the ERP for on its own, and when.
        var erpPolls = parsed.Nodes
            .Where(n => n.Type == NodeCatalog.ErpConnector)
            .Select(n => (Node: n, Settings: Ingestion.ErpInputSettings.Parse(n.Config)))
            .Where(p => p.Settings is not null)
            .Select(p => new
            {
                nodeId = p.Node.Id,
                system = p.Settings!.System,
                connection = p.Settings.Connection,
                path = p.Settings.Path,
                filter = p.Settings.Filter,
                query = p.Settings.Query,
                keyFields = p.Settings.Keys,
                cron = p.Settings.Cron,
                tz = p.Settings.TimeZone,
            })
            .ToList();
        // Scheduled triggers that are switched on (ADR 0026): when the Worker will start runs by itself (the starting data's values are not recorded).
        var scheduledRuns = parsed.Nodes
            .Where(n => n.Type == NodeCatalog.ScheduledTrigger)
            .Select(n => (Node: n, Settings: Ingestion.ScheduledTriggerSettings.Parse(n.Config)))
            .Where(p => p.Settings is not null)
            .Select(p => new { nodeId = p.Node.Id, cron = p.Settings!.Cron, tz = p.Settings.TimeZone })
            .ToList();
        var details = new Dictionary<string, object?> { ["versionId"] = published.Id, ["versionNumber"] = published.VersionNumber, ["contentHash"] = published.ContentHash };
        if (scheduledRuns.Count > 0)
        {
            details["scheduledRuns"] = scheduledRuns;
        }

        if (erpPolls.Count > 0)
        {
            details["erpPolls"] = erpPolls;
        }

        if (databasePolls.Count > 0)
        {
            details["databasePolls"] = databasePolls;
        }

        if (mailboxReads.Count > 0)
        {
            details["mailboxReads"] = mailboxReads;
        }

        if (databaseQueries.Count > 0)
        {
            details["databaseQueries"] = databaseQueries;
        }

        if (databaseWrites.Count > 0)
        {
            details["databaseWrites"] = databaseWrites;
        }

        if (storedProcedures.Count > 0)
        {
            details["storedProcedures"] = storedProcedures;
        }

        if (scripts.Count > 0)
        {
            details["scripts"] = scripts;
        }

        if (ScriptLibraryFreezer.Read(frozenScripts) is { } library)
        {
            // Which shared functions its scripts can call (ADR 0051): the revision and a fingerprint; the text is in that revision's ScriptLibraryChanged entry.
            details["scriptLibrary"] = new { revision = library.Revision, files = library.Files.Select(f => f.Name), sha256 = ScriptLibraryFreezer.Sha256(library.Files) };
        }

        if (frozenCommands.Count > 0)
        {
            details["databaseCommands"] = frozenCommands.Select(c => DatabaseCommandFreezer.AuditDetails(c.Key, c.Value)).ToList();
        }

        if (apiFetches.Count > 0)
        {
            details["apiFetches"] = apiFetches;
        }

        if (lookups.Count > 0)
        {
            details["lookups"] = lookups;
        }

        if (deduplications.Count > 0)
        {
            details["deduplications"] = deduplications;
        }

        if (aiExtractions.Count > 0)
        {
            details["aiExtractions"] = aiExtractions;
        }

        if (aiClassifications.Count > 0)
        {
            details["aiClassifications"] = aiClassifications;
        }

        if (aiPrompts.Count > 0)
        {
            details["aiPrompts"] = aiPrompts;
        }

        if (aiChecks.Count > 0)
        {
            details["aiChecks"] = aiChecks;
        }

        if (redactions.Count > 0)
        {
            details["redactions"] = redactions;
        }

        if (aiDrafts.Count > 0)
        {
            details["aiDrafts"] = aiDrafts;
        }

        if (formLinks.Count > 0)
        {
            details["formLinks"] = formLinks;
        }

        if (smsSends.Count > 0)
        {
            details["smsSends"] = smsSends;
        }

        if (metadataFiles.Count > 0)
        {
            details["metadataFiles"] = metadataFiles;
        }

        if (folderOutputs.Count > 0)
        {
            details["folderOutputs"] = folderOutputs;
        }

        if (excelSheets.Count > 0)
        {
            details["excelSheets"] = excelSheets;
        }

        if (xmlDocuments.Count > 0)
        {
            details["xmlDocuments"] = xmlDocuments;
        }

        if (jsonDocuments.Count > 0)
        {
            details["jsonDocuments"] = jsonDocuments;
        }

        if (csvFiles.Count > 0)
        {
            details["csvFiles"] = csvFiles;
        }

        if (textFiles.Count > 0)
        {
            details["textFiles"] = textFiles;
        }

        if (pdfSeals.Count > 0)
        {
            details["pdfSeals"] = pdfSeals;
        }

        if (pdfProtections.Count > 0)
        {
            details["pdfProtections"] = pdfProtections;
        }

        if (sftpUploads.Count > 0)
        {
            details["sftpUploads"] = sftpUploads;
        }

        if (printDocuments.Count > 0)
        {
            details["printDocuments"] = printDocuments;
        }

        if (ftpsUploads.Count > 0)
        {
            details["ftpsUploads"] = ftpsUploads;
        }

        if (sftpReads.Count > 0)
        {
            details["sftpReads"] = sftpReads;
        }

        if (sharePointReads.Count > 0)
        {
            details["sharePointReads"] = sharePointReads;
        }

        if (azureBlobReads.Count > 0)
        {
            details["azureBlobReads"] = azureBlobReads;
        }

        if (s3Reads.Count > 0)
        {
            details["s3Reads"] = s3Reads;
        }

        if (ftpsReads.Count > 0)
        {
            details["ftpsReads"] = ftpsReads;
        }

        if (zipInputs.Count > 0)
        {
            details["zipInputs"] = zipInputs;
        }

        if (soapCalls.Count > 0)
        {
            details["soapCalls"] = soapCalls;
        }

        if (apiDeliveries.Count > 0)
        {
            details["apiDeliveries"] = apiDeliveries;
        }

        if (signatureRequests.Count > 0)
        {
            details["signatureRequests"] = signatureRequests;
        }

        Audit(Actions.Published, workflow.Id, now, details);
        return await SaveWithConcurrencyAsync(published, ct);
    }

    private async Task<WorkflowValidationDto> ValidateGraphAsync(ParsedDefinition definition, CancellationToken ct)
    {
        // Load only the templates the graph refers to: their names and published version numbers.
        var ids = definition.Nodes
            .Where(n => NodeCatalog.UsesTemplate(n) && n.Config.TryGetProperty("templateId", out var t) && t.ValueKind == JsonValueKind.String)
            .Select(n => Guid.TryParse(n.Config.GetProperty("templateId").GetString(), out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .Distinct()
            .ToList();
        var needsModel = definition.Nodes.Any(n => n.Type == NodeCatalog.MapFields); // the data model is only read for the Map fields check
        // An email template's texts are only read for the check that a PDF password doesn't travel with its document (ADR 0056, 0079).
        var needsLayouts = definition.Nodes.Any(n => n.Type == NodeCatalog.ProtectPdf);
        var rows = ids.Count == 0
            ? []
            : await db.Templates.AsNoTracking()
                .Where(t => ids.Contains(t.Id))
                .Select(t => new
                {
                    t.Id,
                    t.Name,
                    t.Kind,
                    Published = t.Versions.Where(v => v.Status == TemplateVersionStatus.Published).Select(v => v.VersionNumber!.Value).ToList(),
                    Layouts = t.Versions.Where(v => needsLayouts && t.Kind == TemplateKind.Email && v.Status == TemplateVersionStatus.Published)
                        .Select(v => new { Number = v.VersionNumber!.Value, v.Content.Layout }).ToList(),
                    Model = needsModel
                        ? t.Versions.Where(v => v.Status == TemplateVersionStatus.Published).OrderByDescending(v => v.VersionNumber).Select(v => v.Content.DataSchema).FirstOrDefault()
                        : null,
                })
                .ToListAsync(ct);
        var templates = rows.ToDictionary(r => r.Id, r => new TemplateRef(r.Id, r.Name, r.Published.ToHashSet(), Executions.FieldMapper.TemplateFields(r.Model), r.Kind, r.Layouts.ToDictionary(l => l.Number, l => l.Layout)));

        // Approved folder locations (reported by the Worker), only when a folder-input step needs them.
        var locations = definition.Nodes.Any(n => n.Type == NodeCatalog.FolderInput)
            ? await db.FolderLocations.AsNoTracking()
                .Select(l => new FolderLocationRef(l.Key, l.Name, l.AllowInput, l.AllowOutput, l.Enabled))
                .ToDictionaryAsync(l => l.Key, StringComparer.Ordinal, ct)
            : [];
        return GraphValidator.Validate(definition, templates, locations, await DatabaseCommandFreezer.RefsAsync(db, definition, ct), await ExcelTemplateFreezer.ActiveAsync(db, definition, ct));
    }

    private async Task<Result<Versioned<WorkflowVersionDto>>> SaveWithConcurrencyAsync(WorkflowVersion version, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ETag.StaleError();
        }

        return ToVersioned(version);
    }

    private Task<Workflow?> LoadAsync(Guid id, CancellationToken ct) =>
        db.Workflows.Include(w => w.Versions).SingleOrDefaultAsync(w => w.Id == id, ct);

    private void Audit(string action, Guid workflowId, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, workflowId.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("workflow.not_found", $"Workflow {id} was not found.");

    private static AppError NoDraft() => AppError.Conflict("workflow.no_draft",
        "This workflow has no draft. Published versions cannot be changed; start a new draft with POST …/draft.");

    private static WorkflowDto ToDto(Workflow w) =>
        new(w.Id, w.Key, w.Name, w.Description, w.CreatedAt, w.CreatedBy, w.LatestPublished?.VersionNumber, w.Draft?.Id, w.IsActive, w.FormatKey);

    private static Versioned<WorkflowVersionDto> ToVersioned(WorkflowVersion v)
    {
        using var document = JsonDocument.Parse(v.Definition);
        var dto = new WorkflowVersionDto(
            v.Id, v.WorkflowId, v.VersionNumber, v.Status.ToString(), document.RootElement.Clone(), v.ContentHash,
            v.CreatedAt, v.CreatedBy, v.UpdatedAt, v.UpdatedBy, v.PublishedAt, v.PublishedBy);
        return new Versioned<WorkflowVersionDto>(dto, ETag.From(v.RowVersion));
    }

    private static string ConfigText(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    /// <summary>The archive formats an accepted-types list names, as <c>zip</c> / <c>7z</c> / <c>rar</c> codes (ADR 0072 and addendum 1); empty when none.</summary>
    private static string[] ArchiveCodes(string accept)
    {
        var types = Uploads.UploadRules.ParseAccept(accept);
        return [.. Enum.GetValues<Ingestion.ArchiveFormat>().Where(f => Uploads.UploadRules.AcceptsArchive(types, f)).Select(Ingestion.ArchiveFormats.Code)];
    }
}
