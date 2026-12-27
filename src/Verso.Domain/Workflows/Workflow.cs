namespace Verso.Domain.Workflows;

public enum WorkflowVersionStatus
{
    Draft,
    Published,
}

/// <summary>
/// A workflow and its versions. Same invariants as templates: at most one draft; published versions are never
/// modified; version numbers are assigned on publish, starting at 1, without gaps.
/// </summary>
public sealed class Workflow
{
    private readonly List<WorkflowVersion> _versions = [];

    private Workflow() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>Stable key used in the submission URL, e.g. <c>invoice-standard</c>. Unique; never changes.</summary>
    public string Key { get; private set; } = "";

    public string Name { get; private set; } = "";
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";

    /// <summary>
    /// Whether the workflow accepts new runs (submissions) and, for a Folder input trigger, scans its folder. An inactive
    /// workflow is hidden from the default list but never deleted (its versions, runs, archive and audit stay); it can
    /// still be edited and published, and runs already started carry on.
    /// </summary>
    public bool IsActive { get; private set; } = true;

    /// <summary>Key of the format settings its versions freeze when published (ADR 0053); null means the default set.</summary>
    public string? FormatKey { get; private set; }

    public void SetFormat(string? formatKey) => FormatKey = formatKey;

    public IReadOnlyList<WorkflowVersion> Versions => _versions;

    public WorkflowVersion? Draft => _versions.SingleOrDefault(v => v.Status == WorkflowVersionStatus.Draft);

    public WorkflowVersion? LatestPublished => _versions
        .Where(v => v.Status == WorkflowVersionStatus.Published)
        .MaxBy(v => v.VersionNumber);

    public static Workflow Create(string key, string name, string? description, string initialDefinition, string actor, DateTimeOffset now)
    {
        var workflow = new Workflow
        {
            Id = Guid.CreateVersion7(now),
            Key = key,
            Name = name,
            Description = description,
            CreatedAt = now,
            CreatedBy = actor,
        };
        workflow._versions.Add(new WorkflowVersion(workflow.Id, initialDefinition, actor, now));
        return workflow;
    }

    public WorkflowVersion StartDraft(string actor, DateTimeOffset now)
    {
        if (Draft is not null)
        {
            throw new DomainRuleException("workflow.draft_exists", "This workflow already has a draft.");
        }

        var source = LatestPublished
            ?? throw new DomainRuleException("workflow.nothing_published", "There is no published version to start a draft from.");
        var draft = new WorkflowVersion(Id, source.Definition, actor, now);
        _versions.Add(draft);
        return draft;
    }

    public WorkflowVersion SaveDraft(string definition, string actor, DateTimeOffset now)
    {
        var draft = Draft ?? throw NoDraft();
        draft.Update(definition, actor, now);
        return draft;
    }

    /// <param name="formats">The format settings to freeze on the version (JSON, ADR 0049).</param>
    /// <param name="scripts">The shared JavaScript functions to freeze on the version (JSON, ADR 0051); null when it has no JavaScript rule.</param>
    /// <param name="commands">The shared database commands to freeze on the version (JSON, ADR 0052); null when it has no Run command step.</param>
    /// <param name="excelTemplates">The Excel templates to freeze on the version (JSON, ADR 0078); null when no step fills one.</param>
    public WorkflowVersion Publish(string contentHash, string actor, DateTimeOffset now, string? formats = null, string? scripts = null, string? commands = null, string? excelTemplates = null)
    {
        var draft = Draft ?? throw NoDraft();
        var next = (LatestPublished?.VersionNumber ?? 0) + 1;
        draft.MarkPublished(next, contentHash, actor, now, formats, scripts, commands, excelTemplates);
        return draft;
    }

    /// <summary>
    /// Publishes the latest published version again as the next version number with other shared JavaScript functions (ADR 0051) or
    /// shared database commands (ADR 0052) or Excel templates (ADR 0078); the caller passes on from <see cref="LatestPublished"/> those that stay as they were. The same definition, content hash and formats. A draft, if there is one, is left as it is.
    /// </summary>
    public WorkflowVersion Republish(string? scripts, string? commands, string? excelTemplates, string actor, DateTimeOffset now)
    {
        var source = LatestPublished
            ?? throw new DomainRuleException("workflow.nothing_published", "There is no published version to publish again.");
        var version = new WorkflowVersion(Id, source.Definition, actor, now);
        version.MarkPublished(source.VersionNumber!.Value + 1, source.ContentHash!, actor, now, source.Formats, scripts, commands, excelTemplates);
        _versions.Add(version);
        return version;
    }

    /// <summary>Stops new runs. Returns false when it was already inactive.</summary>
    public bool Deactivate()
    {
        var changed = IsActive;
        IsActive = false;
        return changed;
    }

    /// <summary>Allows new runs again. Returns false when it was already active.</summary>
    public bool Activate()
    {
        var changed = !IsActive;
        IsActive = true;
        return changed;
    }

    private static DomainRuleException NoDraft() =>
        new("workflow.no_draft", "This workflow has no draft. Published versions cannot be changed; start a new draft instead.");
}

/// <summary>One version of a workflow: its graph definition (nodes and edges, as JSON).</summary>
public sealed class WorkflowVersion
{
    private WorkflowVersion() { } // EF Core

    internal WorkflowVersion(Guid workflowId, string definition, string actor, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        WorkflowId = workflowId;
        Status = WorkflowVersionStatus.Draft;
        Definition = definition;
        CreatedAt = UpdatedAt = now;
        CreatedBy = UpdatedBy = actor;
    }

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }
    public int? VersionNumber { get; private set; }
    public WorkflowVersionStatus Status { get; private set; }

    /// <summary><c>{ nodes: [{ id, type, title, position, config }], edges: [{ id, source, sourcePort, target, targetPort }] }</c></summary>
    public string Definition { get; private set; } = "";

    /// <summary>SHA-256 (hex) of the canonical definition; set on publish.</summary>
    public string? ContentHash { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";
    public DateTimeOffset? PublishedAt { get; private set; }
    public string? PublishedBy { get; private set; }

    /// <summary>The format settings in force when it was published (JSON, ADR 0049); null for drafts and versions published before.</summary>
    public string? Formats { get; private set; }

    /// <summary>
    /// The shared JavaScript functions in force when it was published (JSON <c>{ revision, script }</c>, ADR 0051); null for drafts, versions without a
    /// JavaScript rule and versions published before.
    /// </summary>
    public string? Scripts { get; private set; }

    /// <summary>
    /// The shared database commands its Run command steps use, as they were when it was published (JSON by key, ADR 0052); null for drafts, versions
    /// without such a step and versions published before.
    /// </summary>
    public string? Commands { get; private set; }

    /// <summary>
    /// Which file of each Excel template its Generate Excel steps fill, as it was when it was published (JSON by key, ADR 0078); null for drafts, versions without
    /// such a step and versions published before.
    /// </summary>
    public string? ExcelTemplates { get; private set; }

    public byte[] RowVersion { get; private set; } = [];

    internal void Update(string definition, string actor, DateTimeOffset now)
    {
        EnsureDraft();
        Definition = definition;
        UpdatedAt = now;
        UpdatedBy = actor;
    }

    internal void MarkPublished(int versionNumber, string contentHash, string actor, DateTimeOffset now, string? formats = null, string? scripts = null, string? commands = null, string? excelTemplates = null)
    {
        EnsureDraft();
        Status = WorkflowVersionStatus.Published;
        VersionNumber = versionNumber;
        ContentHash = contentHash;
        Formats = formats;
        Scripts = scripts;
        Commands = commands;
        ExcelTemplates = excelTemplates;
        PublishedAt = UpdatedAt = now;
        PublishedBy = UpdatedBy = actor;
    }

    private void EnsureDraft()
    {
        if (Status != WorkflowVersionStatus.Draft)
        {
            throw new DomainRuleException("workflow.version_immutable", $"Version {VersionNumber} is published and cannot be changed.");
        }
    }
}
