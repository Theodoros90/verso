namespace Verso.Domain.Ingestion;

/// <summary>Staged (file kept, waiting for a run) → Taken (a run consumed it, bytes dropped) or Expired (never used, bytes dropped).</summary>
public enum UploadStatus
{
    Staged,
    Taken,
    Expired,
}

/// <summary>What an upload is for: the file a File upload run starts with (ADR 0023), a file answer of a form (ADR 0070), one file of an uploaded ZIP, which starts its own run (ADR 0072), or a file read from SharePoint, Azure Blob Storage or Amazon S3, which starts its own run too (ADR 0097, ADR 0098, ADR 0099).</summary>
public enum UploadKind
{
    Run,
    FormFile,
    ZipEntry,
    SharePoint,
    AzureBlob,
    S3,
}

/// <summary>
/// One file uploaded for a workflow's File upload step (ADR 0023) or for a file field of its form (ADR 0070). The bytes are kept only while it is
/// <see cref="UploadStatus.Staged"/>; the record (name, size, hash) stays as the trace.
/// </summary>
public sealed class Upload
{
    public const int MaxFileNameLength = 200;
    public const int MaxExtensionLength = 16;
    public const int MaxContentTypeLength = 100;

    private Upload() { } // EF Core

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }

    /// <summary>The File upload step the file was uploaded to (ADR 0095): the same file starts one run per step. Empty for a form file.</summary>
    public string StartNodeId { get; private set; } = "";

    public UploadKind Kind { get; private set; }

    /// <summary>Sanitised (no path, at most 200 characters).</summary>
    public string FileName { get; private set; } = "";

    /// <summary>Lowercase with the dot, e.g. <c>.pdf</c>.</summary>
    public string Extension { get; private set; } = "";

    public string ContentType { get; private set; } = "";
    public long Size { get; private set; }

    /// <summary>SHA-256 of the bytes, lowercase hex (64 characters).</summary>
    public string Sha256 { get; private set; } = "";

    /// <summary>The file's bytes while Staged; null once Taken or Expired.</summary>
    public byte[]? Content { get; private set; }

    public UploadStatus Status { get; private set; }
    public Guid? ExecutionId { get; private set; }

    /// <summary>A form file's place among the run's form files (1, 2, ...), set when the run takes it; null for a run upload.</summary>
    public int? Position { get; private set; }

    /// <summary>For a file of an uploaded ZIP (ADR 0072): the ZIP's SHA-256 (lowercase hex), so the same ZIP again finds its runs; null otherwise.</summary>
    public string? ZipSha256 { get; private set; }

    /// <summary>For a file of an uploaded ZIP: its number among the ZIP's accepted files (1, 2, ...); null otherwise.</summary>
    public int? ZipNumber { get; private set; }

    public string UploadedBy { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>One file of an uploaded ZIP; it starts its own run (ADR 0072).</summary>
    public static Upload StageZipEntry(
        Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string uploadedBy, DateTimeOffset now, string zipSha256, int zipNumber, string startNodeId = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipSha256);
        ArgumentOutOfRangeException.ThrowIfLessThan(zipNumber, 1);
        var upload = Create(UploadKind.ZipEntry, workflowId, fileName, extension, contentType, content, sha256, uploadedBy, now);
        upload.ZipSha256 = zipSha256;
        upload.ZipNumber = zipNumber;
        upload.StartNodeId = startNodeId;
        return upload;
    }

    public static Upload Stage(
        Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string uploadedBy, DateTimeOffset now, string startNodeId = "")
    {
        var upload = Create(UploadKind.Run, workflowId, fileName, extension, contentType, content, sha256, uploadedBy, now);
        upload.StartNodeId = startNodeId;
        return upload;
    }

    /// <summary>A file a SharePoint folder input read; it starts its own run (ADR 0097). The same content may be staged again: the step's own record of files decides what is new.</summary>
    public static Upload StageSharePoint(
        Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string actor, DateTimeOffset now, string startNodeId)
    {
        var upload = Create(UploadKind.SharePoint, workflowId, fileName, extension, contentType, content, sha256, actor, now);
        upload.StartNodeId = startNodeId;
        return upload;
    }

    /// <summary>A file an Azure Blob input read; it starts its own run (ADR 0098), under the same rules as one from SharePoint.</summary>
    public static Upload StageAzureBlob(
        Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string actor, DateTimeOffset now, string startNodeId)
    {
        var upload = Create(UploadKind.AzureBlob, workflowId, fileName, extension, contentType, content, sha256, actor, now);
        upload.StartNodeId = startNodeId;
        return upload;
    }

    /// <summary>A file an Amazon S3 input read; it starts its own run (ADR 0099), under the same rules as one from SharePoint.</summary>
    public static Upload StageS3(
        Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string actor, DateTimeOffset now, string startNodeId)
    {
        var upload = Create(UploadKind.S3, workflowId, fileName, extension, contentType, content, sha256, actor, now);
        upload.StartNodeId = startNodeId;
        return upload;
    }

    /// <summary>A file answer of a form, staged before the form is sent; no run yet (ADR 0070).</summary>
    public static Upload StageFormFile(Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string uploadedBy, DateTimeOffset now) =>
        Create(UploadKind.FormFile, workflowId, fileName, extension, contentType, content, sha256, uploadedBy, now);

    private static Upload Create(UploadKind kind, Guid workflowId, string fileName, string extension, string contentType, byte[] content, string sha256, string uploadedBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadedBy);
        if (fileName.Length > MaxFileNameLength)
        {
            throw new ArgumentException($"File name is longer than {MaxFileNameLength} characters.", nameof(fileName));
        }

        return new Upload
        {
            Id = Guid.CreateVersion7(now),
            WorkflowId = workflowId,
            Kind = kind,
            FileName = fileName,
            Extension = extension,
            ContentType = contentType,
            Size = content.LongLength,
            Sha256 = sha256,
            Content = content,
            Status = UploadStatus.Staged,
            UploadedBy = uploadedBy,
            CreatedAt = now,
        };
    }

    public void AttachExecution(Guid executionId) => ExecutionId = executionId;

    /// <summary>A run consumed the file. The bytes are dropped; calling it again changes nothing.</summary>
    public void MarkTaken()
    {
        Status = UploadStatus.Taken;
        Content = null;
    }

    /// <summary>A form's run took this form file as its <paramref name="position"/>-th (ADR 0070). Taking it again for the same run changes nothing.</summary>
    public void TakeForForm(Guid executionId, int position)
    {
        if (Kind != UploadKind.FormFile)
        {
            throw new DomainRuleException("upload.kind", $"Upload {Id} is not a form file.");
        }

        if (ExecutionId is { } other && other != executionId)
        {
            throw new DomainRuleException("upload.taken", $"Upload {Id} was taken by another run.");
        }

        ExecutionId = executionId;
        Position = position;
        MarkTaken();
    }

    /// <summary>The file was never used. Only a Staged upload expires.</summary>
    public void Expire()
    {
        if (Status != UploadStatus.Staged)
        {
            throw new DomainRuleException("upload.state", $"Upload {Id} is {Status}, not {UploadStatus.Staged}.");
        }

        Status = UploadStatus.Expired;
        Content = null;
    }
}
