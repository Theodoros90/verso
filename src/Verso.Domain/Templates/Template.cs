namespace Verso.Domain.Templates;

public enum DocumentType
{
    Invoice,
}

/// <summary>What a template makes (ADR 0079). It decides which layout its versions hold.</summary>
public enum TemplateKind
{
    /// <summary>A paged document: PDF or Word.</summary>
    Document,

    /// <summary>The body of an HTML email.</summary>
    Email,
}

/// <summary>
/// A document template and its versions. Invariants: at most one draft at a time; published versions are
/// never modified; version numbers are assigned on publish, starting at 1, without gaps.
/// </summary>
public sealed class Template
{
    private readonly List<TemplateVersion> _versions = [];

    private Template() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>Stable business key, e.g. <c>INV-STD</c>. Unique; never changes.</summary>
    public string Key { get; private set; } = "";

    public string Name { get; private set; } = "";
    public string? Description { get; private set; }
    public DocumentType DocumentType { get; private set; }

    /// <summary>Chosen when the template is created; never changes.</summary>
    public TemplateKind Kind { get; private set; }

    /// <summary>Optional <see cref="DocumentCategory"/>; null means uncategorised.</summary>
    public Guid? CategoryId { get; private set; }

    /// <summary>Key of the <see cref="FormatSettings"/> its versions freeze when published (ADR 0053); null means the default one.</summary>
    public string? FormatKey { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";

    public IReadOnlyList<TemplateVersion> Versions => _versions;

    public TemplateVersion? Draft => _versions.SingleOrDefault(v => v.Status == TemplateVersionStatus.Draft);

    public TemplateVersion? LatestPublished => _versions
        .Where(v => v.Status == TemplateVersionStatus.Published)
        .MaxBy(v => v.VersionNumber);

    /// <summary>Creates a template with an initial draft holding <paramref name="initialContent"/>.</summary>
    public static Template Create(
        string key, string name, string? description, DocumentType documentType,
        TemplateContent initialContent, string actor, DateTimeOffset now, TemplateKind kind = TemplateKind.Document)
    {
        var template = new Template
        {
            Id = Guid.CreateVersion7(now),
            Key = key,
            Name = name,
            Description = description,
            DocumentType = documentType,
            Kind = kind,
            CreatedAt = now,
            CreatedBy = actor,
        };
        template._versions.Add(new TemplateVersion(template.Id, initialContent, actor, now));
        return template;
    }

    public void SetCategory(Guid? categoryId) => CategoryId = categoryId;

    public void SetFormat(string? formatKey) => FormatKey = formatKey;

    /// <summary>Starts a new draft from the latest published version.</summary>
    public TemplateVersion StartDraft(string actor, DateTimeOffset now)
    {
        if (Draft is not null)
        {
            throw new DomainRuleException("template.draft_exists", "This template already has a draft.");
        }

        var source = LatestPublished
            ?? throw new DomainRuleException("template.nothing_published", "There is no published version to start a draft from.");
        var draft = new TemplateVersion(Id, source.Content, actor, now);
        _versions.Add(draft);
        return draft;
    }

    public TemplateVersion SaveDraft(TemplateContent content, string actor, DateTimeOffset now)
    {
        var draft = Draft ?? throw NoDraft();
        draft.Update(content, actor, now);
        return draft;
    }

    /// <summary>Freezes the draft as the next version number.</summary>
    /// <param name="formats">The format settings to freeze on the version (JSON, ADR 0049).</param>
    /// <param name="images">The shared image revisions to freeze on the version (JSON, ADR 0050).</param>
    public TemplateVersion Publish(string contentHash, string actor, DateTimeOffset now, string? formats = null, string? images = null)
    {
        var draft = Draft ?? throw NoDraft();
        var next = (LatestPublished?.VersionNumber ?? 0) + 1;
        draft.MarkPublished(next, contentHash, actor, now, formats, images);
        return draft;
    }

    /// <summary>
    /// Publishes the latest published version's content again as the next version, with other frozen shared images (ADR 0050): how a new
    /// picture reaches a template without anyone editing it. Its format settings are kept. A draft, if any, is left as it is.
    /// </summary>
    public TemplateVersion Republish(string images, string actor, DateTimeOffset now)
    {
        var source = LatestPublished
            ?? throw new DomainRuleException("template.nothing_published", "There is no published version to publish again.");
        var version = new TemplateVersion(Id, source.Content, actor, now);
        version.MarkPublished(source.VersionNumber!.Value + 1, source.ContentHash!, actor, now, source.Formats, images);
        _versions.Add(version);
        return version;
    }

    private static DomainRuleException NoDraft() =>
        new("template.no_draft", "This template has no draft. Published versions cannot be changed; start a new draft instead.");
}
