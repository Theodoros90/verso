using Verso.Application.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Domain.Audit;
using Verso.Domain.Templates;

namespace Verso.Application.Templates;

/// <summary>Template use cases: create, edit the draft, publish, and read versions. Every change is audited.</summary>
public sealed class TemplateService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "Template";

    public static class Actions
    {
        public const string Created = "TemplateCreated";
        public const string DraftCreated = "TemplateDraftCreated";
        public const string DraftSaved = "TemplateDraftSaved";
        public const string Published = "TemplatePublished";
        public const string CategoryChanged = "TemplateCategoryChanged";
        public const string FormatChanged = "TemplateFormatChanged";
        public const string Deleted = "TemplateDeleted";
    }

    /// <summary>
    /// Deletes a template for good (ADR 0058): only one no workflow version (draft or published) names and no run or document used. The database
    /// procedure decides and deletes (with the template's versions and previews) in one transaction with the audit entry, which keeps the key,
    /// name and published version numbers with their content hashes, never the layout. The key can then be used again.
    /// </summary>
    public async Task<Result<bool>> DeleteAsync(Guid id, CancellationToken ct)
    {
        var template = await db.Templates.AsNoTracking()
            .Where(t => t.Id == id)
            .Select(t => new
            {
                t.Key,
                t.Name,
                Published = t.Versions.Where(v => v.Status == TemplateVersionStatus.Published).OrderBy(v => v.VersionNumber).Select(v => new { v.VersionNumber, v.ContentHash }).ToList(),
                Drafts = t.Versions.Count(v => v.Status == TemplateVersionStatus.Draft),
            })
            .SingleOrDefaultAsync(ct);
        if (template is null)
        {
            return NotFound(id);
        }

        var audit = AuditEntry.Record(
            Actions.Deleted, EntityType, id.ToString(), user.Id, user.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { key = template.Key, name = template.Name, publishedVersions = template.Published, drafts = template.Drafts }),
            Activity.Current?.TraceId.ToHexString());
        return await db.DeleteUnusedTemplateAsync(id, audit, ct) switch
        {
            0 => true,
            2 => AppError.Conflict("template.delete_in_workflow", "A workflow names this template, in a draft or a published version. Remove it from the workflow first."),
            3 => AppError.Conflict("template.delete_has_runs", "Runs or documents used this template, so it can't be deleted."),
            _ => NotFound(id),
        };
    }

    public async Task<Result<TemplateDto>> CreateAsync(CreateTemplateRequest request, CancellationToken ct)
    {
        if (TemplateValidation.ValidateCreate(request, out var documentType) is { } errors)
        {
            return AppError.Validation(errors);
        }

        if (await ValidateCategoryAsync(request.CategoryId, null, ct) is { } categoryErrors)
        {
            return AppError.Validation(categoryErrors);
        }

        var key = request.Key!;
        if (await db.Templates.AnyAsync(t => t.Key == key, ct))
        {
            return AppError.Conflict("template.key_taken", $"A template with key '{key}' already exists.");
        }

        var now = clock.GetUtcNow();
        var kind = TemplateKinds.Parse(request.Kind)!.Value;
        var template = Template.Create(
            key, request.Name!.Trim(), request.Description?.Trim(), documentType, kind == TemplateKind.Email ? TemplateContent.EmailStarter : TemplateContent.Empty, user.Id, now, kind);
        template.SetCategory(request.CategoryId);
        db.Templates.Add(template);
        Audit(Actions.Created, template.Id, now, new { key, kind = TemplateKinds.Name(kind), categoryId = request.CategoryId });
        await db.SaveChangesAsync(ct);

        return ToDto(template, await CategoryNameAsync(template.CategoryId, ct));
    }

    public async Task<Result<TemplateDto>> SetCategoryAsync(Guid id, SetTemplateCategoryRequest request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        if (template.CategoryId != request.CategoryId) // setting the same value again is a no-op: no audit row
        {
            if (await ValidateCategoryAsync(request.CategoryId, template.CategoryId, ct) is { } errors)
            {
                return AppError.Validation(errors);
            }

            var from = template.CategoryId;
            template.SetCategory(request.CategoryId);
            Audit(Actions.CategoryChanged, id, clock.GetUtcNow(), new { from, to = request.CategoryId });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(template, await CategoryNameAsync(template.CategoryId, ct));
    }

    /// <summary>Chooses the format set the template's next published version freezes (ADR 0053); null means the default set. Published versions keep theirs.</summary>
    public async Task<Result<TemplateDto>> SetFormatAsync(Guid id, SetFormatRequest request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        if (template.FormatKey != request.FormatKey) // setting the same value again is a no-op: no audit row
        {
            if (await Configuration.FormatSettingsService.ValidateChoiceAsync(db, request.FormatKey, template.FormatKey, ct) is { } errors)
            {
                return AppError.Validation(errors);
            }

            var from = template.FormatKey;
            template.SetFormat(request.FormatKey);
            Audit(Actions.FormatChanged, id, clock.GetUtcNow(), new { from, to = request.FormatKey });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(template, await CategoryNameAsync(template.CategoryId, ct));
    }

    /// <param name="categoryId">null / "none" / a category id; anything else is a 400.</param>
    /// <param name="kind">null (both kinds) / "document" / "email"; anything else is a 400.</param>
    public async Task<Result<PageResult<TemplateSummaryDto>>> ListAsync(int page, int pageSize, string? categoryId, string? kind, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.Templates.AsNoTracking();
        if (categoryId is not null)
        {
            if (categoryId == "none")
            {
                query = query.Where(t => t.CategoryId == null);
            }
            else if (Guid.TryParse(categoryId, out var filterId))
            {
                query = query.Where(t => t.CategoryId == filterId);
            }
            else
            {
                return AppError.Validation(new Dictionary<string, string[]> { ["categoryId"] = ["Use a category id, or 'none' for templates without a category."] });
            }
        }

        if (kind is not null)
        {
            if (TemplateKinds.Parse(kind) is not { } wanted)
            {
                return AppError.Validation(new Dictionary<string, string[]> { ["kind"] = [$"Use {TemplateKinds.Document} or {TemplateKinds.Email}."] });
            }

            query = query.Where(t => t.Kind == wanted);
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderBy(t => t.Key)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(t => new
            {
                t.Id,
                t.Key,
                t.Name,
                t.DocumentType,
                t.Kind,
                LatestPublished = t.Versions.Where(v => v.Status == TemplateVersionStatus.Published).Max(v => v.VersionNumber),
                HasDraft = t.Versions.Any(v => v.Status == TemplateVersionStatus.Draft),
                UpdatedAt = t.Versions.Max(v => v.UpdatedAt),
                t.CategoryId,
                CategoryName = db.DocumentCategories.Where(c => c.Id == t.CategoryId).Select(c => c.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var items = rows.Select(r => new TemplateSummaryDto(
            r.Id, r.Key, r.Name, r.DocumentType.ToString(), r.LatestPublished, r.HasDraft, r.UpdatedAt, r.CategoryId, r.CategoryName, TemplateKinds.Name(r.Kind))).ToList();
        return new PageResult<TemplateSummaryDto>(items, page, pageSize, total);
    }

    public async Task<Result<TemplateDto>> GetAsync(Guid id, CancellationToken ct) =>
        await LoadAsync(id, ct) is { } template ? ToDto(template, await CategoryNameAsync(template.CategoryId, ct)) : NotFound(id);

    public async Task<Result<IReadOnlyList<TemplateVersionSummaryDto>>> ListVersionsAsync(Guid id, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        // Draft first, then published versions newest first.
        IReadOnlyList<TemplateVersionSummaryDto> versions = template.Versions
            .OrderBy(v => v.Status == TemplateVersionStatus.Draft ? 0 : 1)
            .ThenByDescending(v => v.VersionNumber)
            .Select(v => new TemplateVersionSummaryDto(v.Id, v.VersionNumber, v.Status.ToString(), v.ContentHash, v.UpdatedAt, v.UpdatedBy, v.PublishedAt, v.PublishedBy))
            .ToList();
        return Result.Success(versions);
    }

    public async Task<Result<Versioned<TemplateVersionDto>>> GetVersionAsync(Guid id, Guid versionId, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        var version = template.Versions.SingleOrDefault(v => v.Id == versionId);
        return version is null
            ? AppError.NotFound("template.version_not_found", $"Version {versionId} does not belong to template {id}.")
            : ToVersioned(version);
    }

    public async Task<Result<Versioned<TemplateVersionDto>>> GetDraftAsync(Guid id, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        return template.Draft is { } draft ? ToVersioned(draft) : NoDraft();
    }

    public async Task<Result<Versioned<TemplateVersionDto>>> StartDraftAsync(Guid id, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        if (template.Draft is not null)
        {
            return AppError.Conflict("template.draft_exists", "This template already has a draft. Edit it, or publish it first.");
        }

        if (template.LatestPublished is null)
        {
            return AppError.Conflict("template.nothing_published", "There is no published version to start a draft from.");
        }

        var now = clock.GetUtcNow();
        var draft = template.StartDraft(user.Id, now);
        Audit(Actions.DraftCreated, template.Id, now, new { versionId = draft.Id, fromVersion = template.LatestPublished.VersionNumber });
        await db.SaveChangesAsync(ct);

        return ToVersioned(draft);
    }

    public async Task<Result<Versioned<TemplateVersionDto>>> SaveDraftAsync(Guid id, string? ifMatch, SaveDraftRequest request, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        if (template.Draft is not { } draft)
        {
            return NoDraft();
        }

        if (ETag.Check(ifMatch, draft.RowVersion, out var expected) is { } preconditionError)
        {
            return preconditionError;
        }

        if (TemplateValidation.ValidateContent(request, template.Kind, out var content) is { } errors)
        {
            return AppError.Validation(errors);
        }

        var now = clock.GetUtcNow();
        template.SaveDraft(content!, user.Id, now);
        db.SetOriginalRowVersion(draft, expected);
        Audit(Actions.DraftSaved, template.Id, now, new { versionId = draft.Id });

        return await SaveWithConcurrencyAsync(draft, ct);
    }

    public async Task<Result<Versioned<TemplateVersionDto>>> PublishAsync(Guid id, string? ifMatch, CancellationToken ct)
    {
        if (await LoadAsync(id, ct) is not { } template)
        {
            return NotFound(id);
        }

        if (template.Draft is not { } draft)
        {
            return NoDraft();
        }

        if (ETag.Check(ifMatch, draft.RowVersion, out var expected) is { } preconditionError)
        {
            return preconditionError;
        }

        var now = clock.GetUtcNow();
        // The format settings in force now are frozen on the version (ADR 0049), so its documents never change when they do.
        var formats = await Configuration.FormatSettingsService.ResolveAsync(db, template.FormatKey, ct);
        // So are the pictures of the shared images its layout names (ADR 0050); a key with no shared image can't be published.
        var (images, unknown) = await SharedImageFreezer.FreezeAsync(db, draft.Content.Layout, ct);
        if (unknown is not null)
        {
            return SharedImageFreezer.UnknownError(unknown);
        }

        var published = template.Publish(ComputeContentHash(draft.Content), user.Id, now, formats.ToJson(), images);
        db.SetOriginalRowVersion(draft, expected);
        Audit(Actions.Published, template.Id, now, new { versionId = published.Id, versionNumber = published.VersionNumber, contentHash = published.ContentHash, sharedImages = SharedImageFreezer.Read(images) });

        return await SaveWithConcurrencyAsync(published, ct);
    }

    /// <summary>SHA-256 over the parts that determine document output: page settings, layout, data schema (not sample data).</summary>
    public static string ComputeContentHash(TemplateContent content)
    {
        var p = content.PageSettings;
        var page = JsonSerializer.Serialize(new
        {
            size = p.Size,
            orientation = p.Orientation,
            marginsMm = new { top = Normalize(p.MarginTopMm), right = Normalize(p.MarginRightMm), bottom = Normalize(p.MarginBottomMm), left = Normalize(p.MarginLeftMm) },
        });
        return CanonicalJson.Sha256Hex($$"""{"pageSettings":{{page}},"layout":{{content.Layout}},"dataSchema":{{content.DataSchema}}}""");

        // 18, 18.0 and 18.00 must hash the same (the database stores decimal(5,2)).
        static decimal Normalize(decimal d) => decimal.Parse(d.ToString("0.############", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    private async Task<Result<Versioned<TemplateVersionDto>>> SaveWithConcurrencyAsync(TemplateVersion version, CancellationToken ct)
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

    private Task<Template?> LoadAsync(Guid id, CancellationToken ct) =>
        db.Templates.Include(t => t.Versions).SingleOrDefaultAsync(t => t.Id == id, ct);

    private void Audit(string action, Guid templateId, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, templateId.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("template.not_found", $"Template {id} was not found.");

    private static AppError NoDraft() => AppError.Conflict("template.no_draft",
        "This template has no draft. Published versions cannot be changed; start a new draft with POST …/draft.");

    private Task<string?> CategoryNameAsync(Guid? categoryId, CancellationToken ct) =>
        categoryId is null
            ? Task.FromResult<string?>(null)
            : db.DocumentCategories.AsNoTracking().Where(c => c.Id == categoryId).Select(c => c.Name).FirstOrDefaultAsync(ct);

    /// <summary>Null category is always fine. An unknown one is not; a deactivated one only if it is the template's current one.</summary>
    private async Task<IReadOnlyDictionary<string, string[]>?> ValidateCategoryAsync(Guid? categoryId, Guid? currentCategoryId, CancellationToken ct)
    {
        if (categoryId is not { } id || id == currentCategoryId)
        {
            return null;
        }

        var category = await db.DocumentCategories.AsNoTracking().Where(c => c.Id == id).Select(c => new { c.IsActive }).FirstOrDefaultAsync(ct);
        var message = category is null ? "Unknown category." : category.IsActive ? null : "This category is deactivated.";
        return message is null ? null : new Dictionary<string, string[]> { ["categoryId"] = [message] };
    }

    private static TemplateDto ToDto(Template t, string? categoryName) => new(
        t.Id, t.Key, t.Name, t.Description, t.DocumentType.ToString(), t.CreatedAt, t.CreatedBy,
        t.LatestPublished?.VersionNumber, t.Draft?.Id, t.CategoryId, categoryName, t.FormatKey, TemplateKinds.Name(t.Kind));

    private static Versioned<TemplateVersionDto> ToVersioned(TemplateVersion v)
    {
        var p = v.Content.PageSettings;
        var dto = new TemplateVersionDto(
            v.Id, v.TemplateId, v.VersionNumber, v.Status.ToString(),
            new PageSettingsDto(p.Size, p.Orientation, new MarginsDto(p.MarginTopMm, p.MarginRightMm, p.MarginBottomMm, p.MarginLeftMm)),
            Parse(v.Content.Layout), Parse(v.Content.DataSchema), Parse(v.Content.SampleData),
            v.ContentHash, v.CreatedAt, v.CreatedBy, v.UpdatedAt, v.UpdatedBy, v.PublishedAt, v.PublishedBy,
            v.Images is null ? null : SharedImageFreezer.Read(v.Images));
        return new Versioned<TemplateVersionDto>(dto, ETag.From(v.RowVersion));
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
