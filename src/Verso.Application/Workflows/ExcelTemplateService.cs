using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Domain.Audit;
using Verso.Domain.Workflows;
using StoredTemplate = Verso.Domain.Workflows.ExcelTemplate;

namespace Verso.Application.Workflows;

// Excel templates (ADR 0078, docs/api.md#excel-templates): workbooks designed in Excel, kept once and filled by the Generate Excel step of any workflow.

/// <param name="Sheets">What the current file holds: its sheets, the list of each and the placeholders.</param>
/// <param name="Workflows">Workflows whose latest published version uses it.</param>
/// <param name="Outdated">Of those, the ones published with an older file: what "republish" would publish again.</param>
public sealed record ExcelTemplateDto(
    string Key, string Name, bool IsActive, int Revision, int SizeBytes, IReadOnlyList<ExcelTemplateSheet> Sheets, DateTimeOffset UpdatedAt, string UpdatedBy,
    int Workflows, int Outdated);

/// <param name="File">The .xlsx file in base64.</param>
public sealed record CreateExcelTemplateRequest(string? Key, string? Name, string? File);

/// <param name="File">A new .xlsx file in base64; null keeps the current one.</param>
/// <param name="Revision">The revision being changed, so a save over someone else's new file is refused.</param>
public sealed record UpdateExcelTemplateRequest(string? Name, string? File, int? Revision);

public sealed record ExcelTemplateRepublishDto(int Revision, IReadOnlyList<RepublishedWorkflowDto> Workflows);

public sealed record ExcelTemplateFile(string FileName, byte[] Content);

/// <summary>
/// Administrators keep the Excel templates; Generate Excel steps name one by its key. Every file is checked by <see cref="Ingestion.ExcelTemplate.Inspect"/> before it is
/// stored. Publishing a workflow freezes the revisions it uses (<see cref="ExcelTemplateFreezer"/>); <see cref="RepublishAsync"/> brings a new file to the
/// workflows already published. Every change is audited (sizes and SHA-256, never the file).
/// </summary>
public sealed partial class ExcelTemplateService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "ExcelTemplate";
    public const string KeyPattern = "^[a-z][a-z0-9-]{0,47}$";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static class Actions
    {
        public const string Created = "ExcelTemplateCreated";
        public const string Replaced = "ExcelTemplateReplaced";
        public const string Renamed = "ExcelTemplateRenamed";
        public const string Deactivated = "ExcelTemplateDeactivated";
        public const string Activated = "ExcelTemplateActivated";
        public const string Republished = "ExcelTemplateWorkflowsRepublished";
    }

    private sealed record NewFile(byte[] Content, string Sha256, string Sheets);

    public async Task<IReadOnlyList<ExcelTemplateDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.ExcelTemplates.AsNoTracking()
            .Join(db.ExcelTemplateRevisions.AsNoTracking(), t => t.CurrentRevisionId, r => r.Id, (t, r) => new { Template = t, r.SizeBytes, r.Sheets })
            .OrderBy(x => x.Template.Name).ToListAsync(ct);
        var usage = rows.Count == 0 ? [] : await UsageAsync(ct);
        return [.. rows.Select(x => ToDto(x.Template, x.SizeBytes, x.Sheets, usage))];
    }

    public async Task<Result<ExcelTemplateDto>> CreateAsync(CreateExcelTemplateRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var key = request.Key?.Trim() ?? "";
        if (!KeyRegex().IsMatch(key))
        {
            errors["key"] = ["Use lower-case letters, digits and -, starting with a letter (at most 48 characters)."];
        }

        var name = CheckName(request.Name, errors);
        var file = CheckFile(request.File ?? "", errors);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (await db.ExcelTemplates.AnyAsync(t => t.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var (template, revision) = StoredTemplate.Create(key, name, file!.Content, file.Sha256, file.Sheets, user.Id, now);
        db.ExcelTemplates.Add(template);
        db.ExcelTemplateRevisions.Add(revision);
        Audit(Actions.Created, key, now, new { key, name, revision = 1, sizeBytes = revision.SizeBytes, sha256 = revision.Sha256 });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.ExcelTemplates.AnyAsync(t => t.Key == key, CancellationToken.None))
            {
                return KeyTaken(key); // created by someone else at the same moment
            }

            throw;
        }

        return ToDto(template, revision.SizeBytes, revision.Sheets, []);
    }

    public async Task<Result<ExcelTemplateDto>> UpdateAsync(string key, UpdateExcelTemplateRequest request, CancellationToken ct)
    {
        if (await db.ExcelTemplates.SingleOrDefaultAsync(t => t.Key == key, ct) is not { } template)
        {
            return NotFound(key);
        }

        var errors = new Dictionary<string, string[]>();
        var name = CheckName(request.Name, errors);
        var file = request.File is null ? null : CheckFile(request.File, errors);
        if (request.Revision is null)
        {
            errors["revision"] = ["Give the revision you changed."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (request.Revision != template.CurrentRevision)
        {
            return Changed();
        }

        var now = clock.GetUtcNow();
        if (name != template.Name)
        {
            Audit(Actions.Renamed, key, now, new { from = template.Name, to = name });
            template.Rename(name, user.Id, now);
        }

        if (file is not null)
        {
            var current = await db.ExcelTemplateRevisions.AsNoTracking().Where(r => r.Id == template.CurrentRevisionId).Select(r => new { r.Number, r.Sha256 }).SingleAsync(ct);
            if (current.Sha256 != file.Sha256) // the same file again is not a new revision
            {
                var revision = template.Replace(file.Content, file.Sha256, file.Sheets, user.Id, now);
                db.ExcelTemplateRevisions.Add(revision);
                Audit(Actions.Replaced, key, now, new { revision = revision.Number, fromRevision = current.Number, sizeBytes = revision.SizeBytes, sha256 = revision.Sha256 });
            }
        }

        return await SaveAsync(ct) is { } conflict ? conflict : await DtoAsync(template, ct);
    }

    /// <summary>A deactivated template can't be published in a workflow any more; versions already published keep using their file.</summary>
    public async Task<Result<ExcelTemplateDto>> SetActiveAsync(string key, bool active, CancellationToken ct)
    {
        if (await db.ExcelTemplates.SingleOrDefaultAsync(t => t.Key == key, ct) is not { } template)
        {
            return NotFound(key);
        }

        var now = clock.GetUtcNow();
        if (template.SetActive(active, user.Id, now))
        {
            Audit(active ? Actions.Activated : Actions.Deactivated, key, now, new { revision = template.CurrentRevision });
            if (await SaveAsync(ct) is { } conflict)
            {
                return conflict;
            }
        }

        return await DtoAsync(template, ct);
    }

    /// <summary>The current file, for an administrator to change in Excel.</summary>
    public async Task<Result<ExcelTemplateFile>> GetFileAsync(string key, CancellationToken ct)
    {
        var file = await db.ExcelTemplates.AsNoTracking().Where(t => t.Key == key)
            .Join(db.ExcelTemplateRevisions.AsNoTracking(), t => t.CurrentRevisionId, r => r.Id, (t, r) => new { r.Number, r.Content }).SingleOrDefaultAsync(ct);
        return file is null ? NotFound(key) : new ExcelTemplateFile($"{key}-{file.Number}{ExcelWorkbook.Extension}", file.Content);
    }

    /// <summary>
    /// Publishes again every workflow whose latest published version froze an older file of this template: the same definition and other frozen parts with the
    /// current file, as the next version number. Drafts are left as they are.
    /// </summary>
    public async Task<Result<ExcelTemplateRepublishDto>> RepublishAsync(string key, CancellationToken ct)
    {
        if (await db.ExcelTemplates.AsNoTracking().SingleOrDefaultAsync(t => t.Key == key, ct) is not { } template)
        {
            return NotFound(key);
        }

        if (!template.IsActive)
        {
            return AppError.Conflict("excel_template.inactive", $"The Excel template '{key}' is deactivated. Activate it before publishing workflows with it.");
        }

        var sha256 = await db.ExcelTemplateRevisions.AsNoTracking().Where(r => r.Id == template.CurrentRevisionId).Select(r => r.Sha256).SingleAsync(ct);
        var current = new FrozenExcelTemplate(template.CurrentRevisionId, template.CurrentRevision, sha256);
        var outdated = (await UsageAsync(ct)).Where(u => u.Frozen.TryGetValue(key, out var f) && f.Id != current.Id).Select(u => u.WorkflowId).ToList();
        var workflows = await db.Workflows.Include(w => w.Versions).Where(w => outdated.Contains(w.Id)).OrderBy(w => w.Key).ToListAsync(ct);

        var now = clock.GetUtcNow();
        var done = new List<RepublishedWorkflowDto>();
        foreach (var workflow in workflows)
        {
            var source = workflow.LatestPublished!;
            var frozen = new Dictionary<string, FrozenExcelTemplate>(ExcelTemplateFreezer.Read(source.ExcelTemplates), StringComparer.Ordinal) { [key] = current };
            var version = workflow.Republish(source.Scripts, source.Commands, ExcelTemplateFreezer.Write(frozen), user.Id, now);
            db.AuditEntries.Add(AuditEntry.Record(
                WorkflowService.Actions.Published, WorkflowService.EntityType, workflow.Id.ToString(), user.Id, user.Name, now,
                JsonSerializer.Serialize(new
                {
                    versionId = version.Id, versionNumber = version.VersionNumber, contentHash = version.ContentHash,
                    excelTemplates = new[] { new { key, revision = current.Revision, sha256 } },
                }),
                Activity.Current?.TraceId.ToHexString()));
            done.Add(new RepublishedWorkflowDto(workflow.Id, workflow.Key, workflow.Name, version.VersionNumber!.Value));
        }

        if (done.Count > 0)
        {
            Audit(Actions.Republished, key, now, new { revision = current.Revision, workflows = done.Select(d => new { d.Key, d.VersionNumber }) });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A workflow was published by someone else at the same moment: its version number is taken. Nothing was saved.
                return AppError.Conflict("excel_template.republish_conflict", "A workflow was published at the same moment. Try again.");
            }
        }

        return new ExcelTemplateRepublishDto(current.Revision, done);
    }

    private static string CheckName(string? name, Dictionary<string, string[]> errors)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length is 0 or > 100)
        {
            errors["name"] = ["Enter a name (at most 100 characters)."];
        }

        return trimmed;
    }

    /// <summary>The uploaded file when it can be used; otherwise every problem found, each naming its sheet and cell.</summary>
    private static NewFile? CheckFile(string base64, Dictionary<string, string[]> errors)
    {
        const int max = Ingestion.ExcelTemplate.MaxFileBytes;
        if (base64.Length == 0)
        {
            errors["file"] = ["Choose an Excel workbook (.xlsx)."];
            return null;
        }

        string[] tooLarge = ["The file is larger than 1 MB. Large pictures are the usual reason: compress them in Excel (Picture Format, Compress Pictures)."];
        if (base64.Length > ((max + 2) / 3 * 4))
        {
            errors["file"] = tooLarge;
            return null;
        }

        var bytes = new byte[max + 3];
        if (!Convert.TryFromBase64String(base64, bytes, out var length))
        {
            errors["file"] = ["The file isn't valid base64."];
            return null;
        }

        if (length > max) // base64 comes in steps of three bytes, so a file just over the limit gets here
        {
            errors["file"] = tooLarge;
            return null;
        }

        var content = bytes[..length];
        var check = Ingestion.ExcelTemplate.Inspect(content);
        if (check.Problems.Count > 0)
        {
            errors["file"] = [.. check.Problems];
            return null;
        }

        return new NewFile(content, Convert.ToHexStringLower(SHA256.HashData(content)), JsonSerializer.Serialize(check.Sheets, Json));
    }

    /// <summary>The latest published version of each workflow, when it froze any Excel template.</summary>
    private async Task<List<(Guid WorkflowId, IReadOnlyDictionary<string, FrozenExcelTemplate> Frozen)>> UsageAsync(CancellationToken ct)
    {
        var published = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published)
            .Select(v => new { v.WorkflowId, v.VersionNumber, v.ExcelTemplates })
            .ToListAsync(ct);
        return [.. published.GroupBy(v => v.WorkflowId).Select(g => g.MaxBy(v => v.VersionNumber)!).Where(v => v.ExcelTemplates is not null)
            .Select(v => (v.WorkflowId, ExcelTemplateFreezer.Read(v.ExcelTemplates)))];
    }

    private async Task<ExcelTemplateDto> DtoAsync(StoredTemplate template, CancellationToken ct)
    {
        var revision = await db.ExcelTemplateRevisions.AsNoTracking().Where(r => r.Id == template.CurrentRevisionId).Select(r => new { r.SizeBytes, r.Sheets }).SingleAsync(ct);
        return ToDto(template, revision.SizeBytes, revision.Sheets, await UsageAsync(ct));
    }

    private static ExcelTemplateDto ToDto(StoredTemplate t, int sizeBytes, string sheets, IReadOnlyList<(Guid WorkflowId, IReadOnlyDictionary<string, FrozenExcelTemplate> Frozen)> usage) =>
        new(t.Key, t.Name, t.IsActive, t.CurrentRevision, sizeBytes, JsonSerializer.Deserialize<List<ExcelTemplateSheet>>(sheets, Json)!, t.UpdatedAt, t.UpdatedBy,
            usage.Count(u => u.Frozen.ContainsKey(t.Key)), usage.Count(u => u.Frozen.TryGetValue(t.Key, out var f) && f.Id != t.CurrentRevisionId));

    private async Task<AppError?> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException)
        {
            return Changed(); // saved by someone else at the same moment
        }
    }

    private void Audit(string action, string key, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, EntityType, key, user.Id, user.Name, now, JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(string key) => AppError.NotFound("excel_template.not_found", $"There is no Excel template '{key}'.");

    private static AppError KeyTaken(string key) => AppError.Conflict("excel_template.key_taken", $"There is already an Excel template with the key '{key}'.");

    private static AppError Changed() =>
        AppError.Conflict("excel_template.changed", "The template was changed by someone else. Close this form, open the template again and make your change there.");

    [GeneratedRegex(KeyPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();
}

/// <summary>The file of an Excel template as frozen on a workflow version (ADR 0078).</summary>
public sealed record FrozenExcelTemplate(Guid Id, int Revision, string Sha256);

/// <summary>
/// Freezes and reads the Excel templates a workflow uses (ADR 0078), as JSON <c>{ key: { id, revision, sha256 } }</c>. Publishing freezes the current revisions
/// on the version; its runs use those files. Test runs use the current ones.
/// </summary>
public static class ExcelTemplateFreezer
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The current revision of each template this definition's Generate Excel steps name; a key that doesn't exist is left out.</summary>
    public static async Task<IReadOnlyDictionary<string, FrozenExcelTemplate>> CurrentAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct)
    {
        var keys = Keys(definition);
        return keys.Count == 0
            ? new Dictionary<string, FrozenExcelTemplate>()
            : (await db.ExcelTemplates.AsNoTracking().Where(t => keys.Contains(t.Key))
                .Join(db.ExcelTemplateRevisions.AsNoTracking(), t => t.CurrentRevisionId, r => r.Id, (t, r) => new { t.Key, r.Id, r.Number, r.Sha256 }).ToListAsync(ct))
                .ToDictionary(t => t.Key, t => new FrozenExcelTemplate(t.Id, t.Number, t.Sha256), StringComparer.Ordinal);
    }

    /// <summary>What the graph validator needs to know: whether each named template that exists is active.</summary>
    public static async Task<IReadOnlyDictionary<string, bool>> ActiveAsync(IVersoDbContext db, ParsedDefinition definition, CancellationToken ct)
    {
        var keys = Keys(definition);
        return keys.Count == 0
            ? new Dictionary<string, bool>()
            : await db.ExcelTemplates.AsNoTracking().Where(t => keys.Contains(t.Key)).ToDictionaryAsync(t => t.Key, t => t.IsActive, StringComparer.Ordinal, ct);
    }

    private static List<string> Keys(ParsedDefinition definition) =>
        [.. definition.Nodes.Where(n => n.Type == NodeCatalog.GenerateExcel && GenerateExcelStep.FromTemplate(n.Config)).Select(n => GenerateExcelStep.Template(n.Config)).Where(k => k.Length > 0).Distinct()];

    public static string? Write(IReadOnlyDictionary<string, FrozenExcelTemplate> templates) => templates.Count == 0 ? null : JsonSerializer.Serialize(templates, Json);

    public static IReadOnlyDictionary<string, FrozenExcelTemplate> Read(string? json) =>
        json is null ? new Dictionary<string, FrozenExcelTemplate>() : JsonSerializer.Deserialize<Dictionary<string, FrozenExcelTemplate>>(json, Json)!;
}
