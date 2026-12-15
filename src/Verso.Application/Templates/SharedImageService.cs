using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Domain.Audit;
using Verso.Domain.Templates;
using Verso.Rendering.Layout;

namespace Verso.Application.Templates;

// Shared images (ADR 0050, docs/api.md#shared-images): pictures such as the company logo that templates name by key.

/// <param name="Templates">Templates whose latest published version uses the image.</param>
/// <param name="Outdated">Of those, the ones published with an older picture: what "republish" would publish again.</param>
public sealed record SharedImageSummaryDto(
    string Key, string Name, int Revision, Guid RevisionId, string ContentType, int SizeBytes, DateTimeOffset UpdatedAt, string UpdatedBy,
    int Templates, int Outdated);

/// <summary>One picture of a shared image, with its bytes as a <c>data:</c> URI.</summary>
public sealed record SharedImageDto(
    string Key, string Name, int Revision, Guid RevisionId, string ContentType, int SizeBytes, string DataUri, DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed record CreateSharedImageRequest(string? Key, string? Name, string? DataUri);

/// <param name="DataUri">A new picture; null keeps the current one.</param>
public sealed record UpdateSharedImageRequest(string? Name, string? DataUri);

public sealed record RepublishedTemplateDto(Guid TemplateId, string Key, string Name, int VersionNumber);

public sealed record SharedImageRepublishDto(string Key, int Revision, IReadOnlyList<RepublishedTemplateDto> Templates);

/// <summary>
/// Administrators keep shared images; templates name them by key. Each new picture is a new revision; publishing a template freezes the
/// revisions its layout uses (<see cref="SharedImageFreezer"/>), and <see cref="RepublishAsync"/> publishes the templates still on an older
/// picture again, unchanged otherwise. Every change is audited (sizes and SHA-256, never the picture).
/// </summary>
public sealed partial class SharedImageService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "SharedImage";
    public const int MaxNameLength = 100;

    public static class Actions
    {
        public const string Created = "SharedImageCreated";
        public const string Replaced = "SharedImageReplaced";
        public const string Renamed = "SharedImageRenamed";
        public const string Republished = "SharedImageTemplatesRepublished";
    }

    [GeneratedRegex("^data:(image/png|image/jpeg);base64,([A-Za-z0-9+/]+={0,2})$")]
    private static partial Regex DataUriPattern();

    public async Task<IReadOnlyList<SharedImageSummaryDto>> ListAsync(CancellationToken ct)
    {
        var images = await db.SharedImages.AsNoTracking().OrderBy(i => i.Key).ToListAsync(ct);
        var currentIds = images.Select(i => i.CurrentRevisionId).ToList();
        var revisions = await db.SharedImageRevisions.AsNoTracking()
            .Where(r => currentIds.Contains(r.Id))
            .Select(r => new { r.Id, r.ContentType, r.SizeBytes })
            .ToDictionaryAsync(r => r.Id, ct);
        var usage = await LatestPublishedImagesAsync(ct);

        return [.. images.Select(i =>
        {
            var users = usage.Where(u => u.Images.ContainsKey(i.Key)).ToList();
            var r = revisions[i.CurrentRevisionId];
            return new SharedImageSummaryDto(i.Key, i.Name, i.CurrentRevision, i.CurrentRevisionId, r.ContentType, r.SizeBytes, i.UpdatedAt, i.UpdatedBy,
                users.Count, users.Count(u => u.Images[i.Key] != i.CurrentRevisionId));
        })];
    }

    /// <param name="revisionId">A revision of this image (a published version's frozen picture); null for the current one.</param>
    public async Task<Result<SharedImageDto>> GetAsync(string key, Guid? revisionId, CancellationToken ct)
    {
        if (await db.SharedImages.AsNoTracking().SingleOrDefaultAsync(i => i.Key == key, ct) is not { } image)
        {
            return NotFound(key);
        }

        var id = revisionId ?? image.CurrentRevisionId;
        var revision = await db.SharedImageRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id && r.SharedImageId == image.Id, ct);
        return revision is null
            ? AppError.NotFound("shared_image.revision_not_found", $"Revision {id} is not a picture of the shared image '{key}'.")
            : ToDto(image, revision);
    }

    public async Task<Result<SharedImageDto>> CreateAsync(CreateSharedImageRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!SharedImages.IsValidKey(request.Key))
        {
            errors["key"] = [SharedImages.KeyRule];
        }

        var name = CheckName(request.Name, errors);
        var picture = CheckPicture(request.DataUri, required: true, errors);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!;
        if (await db.SharedImages.AnyAsync(i => i.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var (image, revision) = SharedImage.Create(key, name!, picture!.Value.ContentType, picture.Value.Bytes, picture.Value.Sha256, user.Id, now);
        db.SharedImages.Add(image);
        db.SharedImageRevisions.Add(revision);
        Audit(Actions.Created, key, now, new { key, name, revision = 1, contentType = revision.ContentType, sizeBytes = revision.SizeBytes, sha256 = revision.Sha256 });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return KeyTaken(key); // created by someone else at the same moment
        }

        return ToDto(image, revision);
    }

    public async Task<Result<SharedImageDto>> UpdateAsync(string key, UpdateSharedImageRequest request, CancellationToken ct)
    {
        if (await db.SharedImages.SingleOrDefaultAsync(i => i.Key == key, ct) is not { } image)
        {
            return NotFound(key);
        }

        var errors = new Dictionary<string, string[]>();
        var name = CheckName(request.Name, errors);
        var picture = CheckPicture(request.DataUri, required: false, errors);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var now = clock.GetUtcNow();
        if (name != image.Name)
        {
            Audit(Actions.Renamed, key, now, new { from = image.Name, to = name });
            image.Rename(name!, user.Id, now);
        }

        var current = await db.SharedImageRevisions.AsNoTracking().SingleAsync(r => r.Id == image.CurrentRevisionId, ct);
        var revision = current;
        if (picture is { } p && p.Sha256 != current.Sha256) // the same picture again is not a new revision
        {
            revision = image.Replace(p.ContentType, p.Bytes, p.Sha256, user.Id, now);
            db.SharedImageRevisions.Add(revision);
            Audit(Actions.Replaced, key, now, new
            {
                revision = revision.Number, fromRevision = current.Number, contentType = revision.ContentType, sizeBytes = revision.SizeBytes, sha256 = revision.Sha256,
            });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Busy(key);
        }

        return ToDto(image, revision);
    }

    /// <summary>
    /// Publishes again every template whose latest published version froze an older picture of this image: the same content, formats and other
    /// images, with this image's current picture, as the next version number. Drafts are left as they are. Workflows that use the latest
    /// published version get the new picture from their next run; a workflow pinned to a version number keeps that version's picture.
    /// </summary>
    public async Task<Result<SharedImageRepublishDto>> RepublishAsync(string key, CancellationToken ct)
    {
        if (await db.SharedImages.AsNoTracking().SingleOrDefaultAsync(i => i.Key == key, ct) is not { } image)
        {
            return NotFound(key);
        }

        var outdated = (await LatestPublishedImagesAsync(ct))
            .Where(u => u.Images.TryGetValue(key, out var revision) && revision != image.CurrentRevisionId)
            .ToList();
        var ids = outdated.Select(u => u.TemplateId).ToList();
        var templates = await db.Templates.Include(t => t.Versions).Where(t => ids.Contains(t.Id)).OrderBy(t => t.Key).ToListAsync(ct);

        var now = clock.GetUtcNow();
        var done = new List<RepublishedTemplateDto>();
        foreach (var template in templates)
        {
            var images = SharedImageFreezer.Read(template.LatestPublished!.Images);
            images[key] = image.CurrentRevisionId;
            var version = template.Republish(SharedImageFreezer.Write(images)!, user.Id, now);
            db.AuditEntries.Add(AuditEntry.Record(
                TemplateService.Actions.Published, TemplateService.EntityType, template.Id.ToString(), user.Id, user.Name, now,
                JsonSerializer.Serialize(new { versionId = version.Id, versionNumber = version.VersionNumber, contentHash = version.ContentHash, sharedImage = key, revision = image.CurrentRevision }),
                Activity.Current?.TraceId.ToHexString()));
            done.Add(new RepublishedTemplateDto(template.Id, template.Key, template.Name, version.VersionNumber!.Value));
        }

        if (done.Count > 0)
        {
            Audit(Actions.Republished, key, now, new { revision = image.CurrentRevision, templates = done.Select(d => new { d.Key, d.VersionNumber }) });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A template was published by someone else at the same moment: its version number is taken. Nothing was saved.
                return AppError.Conflict("shared_image.republish_conflict", "A template was published at the same moment. Try again.");
            }
        }

        return new SharedImageRepublishDto(key, image.CurrentRevision, done);
    }

    /// <summary>Each template's latest published version and the images it froze (only templates whose latest version froze any).</summary>
    private async Task<List<(Guid TemplateId, Dictionary<string, Guid> Images)>> LatestPublishedImagesAsync(CancellationToken ct)
    {
        var published = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Published)
            .Select(v => new { v.TemplateId, v.VersionNumber, v.Images })
            .ToListAsync(ct);
        return [.. published
            .GroupBy(v => v.TemplateId)
            .Select(g => g.MaxBy(v => v.VersionNumber)!)
            .Where(v => v.Images is not null)
            .Select(v => (v.TemplateId, SharedImageFreezer.Read(v.Images)))];
    }

    private static string? CheckName(string? name, Dictionary<string, string[]> errors)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength)
        {
            errors["name"] = [$"Give the image a name of 1–{MaxNameLength} characters."];
            return null;
        }

        return trimmed;
    }

    /// <summary>A PNG or JPEG <c>data:</c> URI of at most the layout's image size whose bytes really are that type.</summary>
    private static (string ContentType, byte[] Bytes, string Sha256)? CheckPicture(string? dataUri, bool required, Dictionary<string, string[]> errors)
    {
        if (dataUri is null)
        {
            if (required)
            {
                errors["dataUri"] = ["Choose a PNG or JPEG picture."];
            }

            return null;
        }

        var match = dataUri.Length <= LayoutParser.MaxImageDataUriChars ? DataUriPattern().Match(dataUri) : Match.Empty;
        byte[]? bytes = null;
        if (match.Success)
        {
            try
            {
                bytes = Convert.FromBase64String(match.Groups[2].Value);
            }
            catch (FormatException)
            {
                bytes = null;
            }
        }

        var contentType = match.Success ? match.Groups[1].Value : "";
        if (bytes is null || !LooksLike(contentType, bytes))
        {
            errors["dataUri"] = [dataUri.Length > LayoutParser.MaxImageDataUriChars
                ? "The picture is larger than about 500 KB."
                : "Must be a PNG or JPEG picture: data:image/png;base64,… or data:image/jpeg;base64,…"];
            return null;
        }

        return (contentType, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));

        static bool LooksLike(string type, byte[] b) => type == SharedImageRevision.Png
            ? b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
    }

    private void Audit(string action, string key, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, key, user.Id, user.Name, now, JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static SharedImageDto ToDto(SharedImage i, SharedImageRevision r) =>
        new(i.Key, i.Name, r.Number, r.Id, r.ContentType, r.SizeBytes, r.DataUri, i.UpdatedAt, i.UpdatedBy);

    private static AppError NotFound(string key) => AppError.NotFound("shared_image.not_found", $"There is no shared image '{key}'.");

    private static AppError KeyTaken(string key) => AppError.Conflict("shared_image.key_taken", $"A shared image with key '{key}' already exists.");

    private static AppError Busy(string key) =>
        AppError.Conflict("shared_image.changed", $"The shared image '{key}' was changed by someone else at the same moment. Reload it and try again.");
}

/// <summary>
/// Freezes and fills in shared images (ADR 0050). Publishing freezes the current revision of each key a layout uses; rendering a published
/// version fills in its frozen pictures, rendering a draft the current ones.
/// </summary>
public static class SharedImageFreezer
{
    /// <summary>
    /// The images JSON to freeze for a layout (null when it names none), or the first key with no shared image as <c>Unknown</c>.
    /// </summary>
    public static async Task<(string? Images, string? Unknown)> FreezeAsync(IVersoDbContext db, string layoutJson, CancellationToken ct)
    {
        var (layout, _) = LayoutParser.Parse(layoutJson);
        var keys = layout is null ? [] : SharedImages.Keys(layout);
        if (keys.Count == 0)
        {
            return (null, null);
        }

        var current = await db.SharedImages.AsNoTracking().Where(i => keys.Contains(i.Key)).ToDictionaryAsync(i => i.Key, i => i.CurrentRevisionId, ct);
        if (keys.FirstOrDefault(k => !current.ContainsKey(k)) is { } unknown)
        {
            return (null, unknown);
        }

        return (Write(current), null);
    }

    /// <summary>The 409 for publishing a layout that names a shared image that doesn't exist.</summary>
    public static AppError UnknownError(string key) => AppError.Conflict("template.shared_image_unknown", SharedImages.MissingMessage(key));

    /// <summary>The layout with the pictures frozen on a published version (<paramref name="imagesJson"/>).</summary>
    public static async Task<TemplateLayout> BindFrozenAsync(IVersoDbContext db, TemplateLayout layout, string? imagesJson, CancellationToken ct)
    {
        var frozen = Read(imagesJson);
        if (frozen.Count == 0)
        {
            return layout;
        }

        var ids = frozen.Values.ToList();
        var revisions = await db.SharedImageRevisions.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        return SharedImages.Bind(layout, frozen
            .Where(f => revisions.ContainsKey(f.Value))
            .ToDictionary(f => f.Key, f => revisions[f.Value].DataUri, StringComparer.Ordinal));
    }

    /// <summary>The layout with the current pictures: for drafts, previews and anything not yet published.</summary>
    public static async Task<TemplateLayout> BindCurrentAsync(IVersoDbContext db, TemplateLayout layout, CancellationToken ct)
    {
        var keys = SharedImages.Keys(layout);
        if (keys.Count == 0)
        {
            return layout;
        }

        var current = await db.SharedImages.AsNoTracking().Where(i => keys.Contains(i.Key))
            .Join(db.SharedImageRevisions.AsNoTracking(), i => i.CurrentRevisionId, r => r.Id, (i, r) => new { i.Key, r })
            .ToListAsync(ct);
        return SharedImages.Bind(layout, current.ToDictionary(c => c.Key, c => c.r.DataUri, StringComparer.Ordinal));
    }

    public static Dictionary<string, Guid> Read(string? json) =>
        json is null ? new(StringComparer.Ordinal) : new(JsonSerializer.Deserialize<Dictionary<string, Guid>>(json)!, StringComparer.Ordinal);

    public static string? Write(IReadOnlyDictionary<string, Guid> images) =>
        images.Count == 0 ? null : JsonSerializer.Serialize(images.OrderBy(i => i.Key, StringComparer.Ordinal).ToDictionary(i => i.Key, i => i.Value.ToString("D", CultureInfo.InvariantCulture)));
}
