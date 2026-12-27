namespace Verso.Domain.Workflows;

/// <summary>
/// A workbook designed in Excel that Generate Excel steps fill (ADR 0078). Steps name it by <see cref="Key"/>; each file an administrator uploads is a new,
/// never-changed <see cref="ExcelTemplateRevision"/>, and publishing a workflow freezes the current one. Deactivated, never deleted: published workflow
/// versions keep pointing at their revisions (the workflows schema denies DELETE).
/// </summary>
public sealed class ExcelTemplate
{
    private ExcelTemplate() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>What a Generate Excel step stores; never changes.</summary>
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public bool IsActive { get; private set; }
    public Guid CurrentRevisionId { get; private set; }

    /// <summary>The number of <see cref="CurrentRevisionId"/>: 1 for the first file, then 2, 3…</summary>
    public int CurrentRevision { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    /// <summary>Optimistic concurrency token: two administrators replacing the file at once can't both win.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public static (ExcelTemplate Template, ExcelTemplateRevision Revision) Create(
        string key, string name, byte[] content, string sha256, string sheets, string actor, DateTimeOffset now)
    {
        var template = new ExcelTemplate { Id = Guid.CreateVersion7(now), Key = key, Name = name, IsActive = true, CreatedAt = now, CreatedBy = actor };
        return (template, template.Replace(content, sha256, sheets, actor, now));
    }

    public void Rename(string name, string actor, DateTimeOffset now)
    {
        Name = name;
        UpdatedAt = now;
        UpdatedBy = actor;
    }

    /// <summary>A new file: the next revision becomes current. The old one is kept for the versions that froze it.</summary>
    public ExcelTemplateRevision Replace(byte[] content, string sha256, string sheets, string actor, DateTimeOffset now)
    {
        var revision = new ExcelTemplateRevision(Id, CurrentRevision + 1, content, sha256, sheets, actor, now);
        CurrentRevisionId = revision.Id;
        CurrentRevision = revision.Number;
        UpdatedAt = now;
        UpdatedBy = actor;
        return revision;
    }

    /// <summary>Returns false when nothing changed.</summary>
    public bool SetActive(bool active, string actor, DateTimeOffset now)
    {
        if (IsActive == active)
        {
            return false;
        }

        IsActive = active;
        UpdatedAt = now;
        UpdatedBy = actor;
        return true;
    }
}

/// <summary>One uploaded file of an <see cref="ExcelTemplate"/>. Never changed or deleted.</summary>
public sealed class ExcelTemplateRevision
{
    private ExcelTemplateRevision() { } // EF Core

    internal ExcelTemplateRevision(Guid excelTemplateId, int number, byte[] content, string sha256, string sheets, string actor, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        ExcelTemplateId = excelTemplateId;
        Number = number;
        Content = content;
        SizeBytes = content.Length;
        Sha256 = sha256;
        Sheets = sheets;
        CreatedAt = now;
        CreatedBy = actor;
    }

    public Guid Id { get; private set; }
    public Guid ExcelTemplateId { get; private set; }
    public int Number { get; private set; }
    public byte[] Content { get; private set; } = [];
    public int SizeBytes { get; private set; }
    public string Sha256 { get; private set; } = "";

    /// <summary>What the upload check found (JSON): each sheet's name, list and placeholders.</summary>
    public string Sheets { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
}
