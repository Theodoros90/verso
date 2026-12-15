namespace Verso.Domain.Templates;

/// <summary>
/// A picture shared by templates, such as the company logo (ADR 0050). Templates name it by <see cref="Key"/>; each picture an administrator
/// uploads is a new, never-changed <see cref="SharedImageRevision"/>, and <see cref="CurrentRevisionId"/> is the one drafts use and publishing
/// freezes. Shared images are never deleted: published template versions keep pointing at their revisions.
/// </summary>
public sealed class SharedImage
{
    private SharedImage() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>Stable key used in layouts (<c>props.shared</c>), e.g. <c>logo</c>. Unique; never changes.</summary>
    public string Key { get; private set; } = "";

    public string Name { get; private set; } = "";
    public Guid CurrentRevisionId { get; private set; }

    /// <summary>The number of <see cref="CurrentRevisionId"/>: 1 for the first picture, then 2, 3…</summary>
    public int CurrentRevision { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    /// <summary>Optimistic concurrency token: two administrators replacing the picture at once can't both win.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public static (SharedImage Image, SharedImageRevision Revision) Create(
        string key, string name, string contentType, byte[] content, string sha256, string actor, DateTimeOffset now)
    {
        var image = new SharedImage
        {
            Id = Guid.CreateVersion7(now),
            Key = key,
            Name = name,
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
        };
        var revision = new SharedImageRevision(image.Id, 1, contentType, content, sha256, actor, now);
        image.CurrentRevisionId = revision.Id;
        image.CurrentRevision = 1;
        return (image, revision);
    }

    public void Rename(string name, string actor, DateTimeOffset now)
    {
        Name = name;
        UpdatedAt = now;
        UpdatedBy = actor;
    }

    /// <summary>A new picture: the next revision becomes current. The old revision is kept for the versions that froze it.</summary>
    public SharedImageRevision Replace(string contentType, byte[] content, string sha256, string actor, DateTimeOffset now)
    {
        var revision = new SharedImageRevision(Id, CurrentRevision + 1, contentType, content, sha256, actor, now);
        CurrentRevisionId = revision.Id;
        CurrentRevision = revision.Number;
        UpdatedAt = now;
        UpdatedBy = actor;
        return revision;
    }
}

/// <summary>One picture of a <see cref="SharedImage"/>. Never changed or deleted.</summary>
public sealed class SharedImageRevision
{
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";

    private SharedImageRevision() { } // EF Core

    internal SharedImageRevision(Guid sharedImageId, int number, string contentType, byte[] content, string sha256, string actor, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        SharedImageId = sharedImageId;
        Number = number;
        ContentType = contentType;
        Content = content;
        SizeBytes = content.Length;
        Sha256 = sha256;
        CreatedAt = now;
        CreatedBy = actor;
    }

    public Guid Id { get; private set; }
    public Guid SharedImageId { get; private set; }
    public int Number { get; private set; }

    /// <summary><see cref="Png"/> or <see cref="Jpeg"/>.</summary>
    public string ContentType { get; private set; } = "";

    public byte[] Content { get; private set; } = [];
    public int SizeBytes { get; private set; }
    public string Sha256 { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";

    public string DataUri => $"data:{ContentType};base64,{Convert.ToBase64String(Content)}";
}
