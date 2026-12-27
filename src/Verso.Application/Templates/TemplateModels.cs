using System.Text.Json;

namespace Verso.Application.Templates;

// Request and response shapes of the template API. Documented in docs/api.md; changes must update it.

public sealed record CreateTemplateRequest(string? Key, string? Name, string? Description, string? DocumentType, Guid? CategoryId = null, string? Kind = null);

/// <summary>The kinds of template as the API writes them (ADR 0079): <c>document</c> and <c>email</c>.</summary>
public static class TemplateKinds
{
    public const string Document = "document";
    public const string Email = "email";

    public static string Name(Domain.Templates.TemplateKind kind) => kind == Domain.Templates.TemplateKind.Email ? Email : Document;

    /// <summary>Null when it isn't a kind; nothing given means a document.</summary>
    public static Domain.Templates.TemplateKind? Parse(string? name) => name switch
    {
        null or Document => Domain.Templates.TemplateKind.Document,
        Email => Domain.Templates.TemplateKind.Email,
        _ => null,
    };
}

/// <summary>Assigns the template to a category, or clears it when <c>CategoryId</c> is null.</summary>
public sealed record SetTemplateCategoryRequest(Guid? CategoryId);


public sealed record MarginsDto(decimal Top, decimal Right, decimal Bottom, decimal Left);

public sealed record PageSettingsDto(string? Size, string? Orientation, MarginsDto? MarginsMm);

/// <summary>Full replacement of the draft content. All four parts are required, except that an email template has no page settings (they are ignored).</summary>
public sealed record SaveDraftRequest(PageSettingsDto? PageSettings, JsonElement? Layout, JsonElement? DataSchema, JsonElement? SampleData);

public sealed record TemplateSummaryDto(
    Guid Id, string Key, string Name, string DocumentType, int? LatestPublishedVersion, bool HasDraft, DateTimeOffset UpdatedAt,
    Guid? CategoryId, string? CategoryName, string Kind = TemplateKinds.Document);

public sealed record TemplateDto(
    Guid Id, string Key, string Name, string? Description, string DocumentType,
    DateTimeOffset CreatedAt, string CreatedBy, int? LatestPublishedVersion, Guid? DraftVersionId,
    Guid? CategoryId, string? CategoryName, string? FormatKey = null, string Kind = TemplateKinds.Document);

public sealed record TemplateVersionSummaryDto(
    Guid VersionId, int? VersionNumber, string Status, string? ContentHash,
    DateTimeOffset UpdatedAt, string UpdatedBy, DateTimeOffset? PublishedAt, string? PublishedBy);

public sealed record TemplateVersionDto(
    Guid VersionId, Guid TemplateId, int? VersionNumber, string Status,
    PageSettingsDto PageSettings, JsonElement Layout, JsonElement DataSchema, JsonElement SampleData,
    string? ContentHash, DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset UpdatedAt, string UpdatedBy,
    DateTimeOffset? PublishedAt, string? PublishedBy,
    IReadOnlyDictionary<string, Guid>? Images = null);

public sealed record PageResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);
