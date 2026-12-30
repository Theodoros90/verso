using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.Uploads;

/// <summary>
/// A person uploads one file to a workflow that starts with File upload (ADR 0023). In order: the workflow exists; it is active,
/// published and its latest published version starts with a File upload step for signed-in staff; the file is within the size
/// limit and passes <see cref="UploadRules.Check"/>; the same file (SHA-256) was not uploaded to this step before (a workflow may have several File upload steps, ADR 0095). Then the
/// bytes are staged in <c>ingestion.Uploads</c> and a run is submitted whose input is a reference to the file (plus the text of a
/// small text file), never the bytes. The staged row, the run and the <c>FileUploaded</c> audit entry are committed together.
/// The API never writes the document store: the Worker copies the bytes there when the run starts.
/// </summary>
public sealed partial class UploadService(
    IVersoDbContext db, ExecutionService executions, ICurrentUser user, TimeProvider clock, IOptions<UploadOptions> options, ILogger<UploadService> logger,
    Ingestion.IArchiveReader? archives = null)
{
    public const string EntityType = "Upload";

    /// <summary>The run's idempotency key is this prefix plus the upload id (<c>N</c> format).</summary>
    public const string KeyPrefix = "upload:";

    public static class Actions
    {
        /// <summary><c>{ uploadId, workflowKey, fileName (sanitised), size, sha256 }</c>, never content or the name as sent.</summary>
        public const string FileUploaded = "FileUploaded";

        /// <summary><c>{ workflowKey, rule }</c>: only the code of the rule that failed.</summary>
        public const string FileUploadRejected = "FileUploadRejected";
    }

    /// <summary>The payload keeps the text as it is (no <c><</c> for every <c>&lt;</c>), so an XML file is not inflated past the data limit.</summary>
    private static readonly JsonSerializerOptions PayloadJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly UTF8Encoding Utf8 = new(false, false);

    public async Task<Result<UploadSettingsDto>> SettingsAsync(string workflowKey, CancellationToken ct, string? start = null)
    {
        var target = await FindTargetAsync(workflowKey, start, ct);
        if (target.Error is not null)
        {
            return target.Error;
        }

        List<string> accept = [];
        foreach (var type in target.Types)
        {
            accept.Add(type.Extension);
            if (type.Extension == ".jpg")
            {
                accept.Add(".jpeg"); // accepted as JPG too, so the dialog refuses exactly what the server refuses
            }

            if (type.Extension == UploadRules.TiffExtension)
            {
                accept.Add(".tiff"); // the same for TIFF
            }
        }

        return new UploadSettingsDto(accept, target.MaxBytes);
    }

    /// <summary>
    /// The endpoint stopped reading a file larger than <see cref="UploadSettingsDto.MaxBytes"/> (or a body over the request limit):
    /// audits <c>FileUploadRejected</c> with the rule and returns the same <c>upload.too_large</c> error <see cref="AcceptAsync"/> gives.
    /// </summary>
    public async Task<AppError> TooLargeAsync(string workflowKey, CancellationToken ct, string? start = null)
    {
        var target = await FindTargetAsync(workflowKey, start, ct);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var problem = TooLarge(target.MaxBytes);
        await RejectAsync(target.WorkflowId, workflowKey, problem.Code, ct);
        return ToError(problem);
    }

    private static UploadProblem TooLarge(long maxBytes) =>
        new("upload.too_large", $"The file is larger than the largest file this workflow accepts ({maxBytes:N0} bytes).");

    private static AppError ToError(UploadProblem problem) =>
        new(ErrorKind.Validation, problem.Code, problem.Message, new Dictionary<string, string[]> { ["file"] = [problem.Message] });

    public async Task<Result<Submission>> AcceptAsync(string workflowKey, string fileName, byte[] content, string? correlationId, CancellationToken ct, string? start = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = await FindTargetAsync(workflowKey, start, ct);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var problem = content.LongLength > target.MaxBytes ? TooLarge(target.MaxBytes) : UploadRules.Check(fileName, content, target.Types);
        if (problem is not null)
        {
            await RejectAsync(target.WorkflowId, workflowKey, problem.Code, ct);
            return ToError(problem);
        }

        var type = UploadRules.Match(fileName, target.Types)!; // Check passed, so the extension matched
        if (Ingestion.ArchiveFormats.IsArchiveName("x" + type.Extension))
        {
            // An archive starts one run per file inside (ADR 0072 and addendum 1); the endpoint sends it to AcceptZipAsync. Never staged as one file.
            return AppError.Validation(new Dictionary<string, string[]> { ["file"] = ["An archive starts one run per file inside it; send it to AcceptZipAsync."] });
        }

        var sha256 = DocumentKeys.Sha256Hex(content);
        if (await FindDuplicateAsync(target, sha256, ct) is { } duplicate)
        {
            return duplicate;
        }

        var now = clock.GetUtcNow();
        var upload = Upload.Stage(target.WorkflowId, StoredName(fileName, type.Extension), type.Extension, type.ContentType, content, sha256, user.Id, now, target.NodeId);
        var audit = AuditEntry.Record(Actions.FileUploaded, EntityType, upload.Id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { uploadId = upload.Id, workflowKey, fileName = upload.FileName, size = upload.Size, sha256 }),
            Activity.Current?.TraceId.ToHexString());

        // Tracked now, saved by the submission's own SaveChanges: the row, the run and the audit entry commit together or not at all.
        db.Uploads.Add(upload);
        db.AuditEntries.Add(audit);
        Result<Submission> submitted;
        try
        {
            using var payload = Payload(upload, content, type);
            submitted = await executions.SubmitAsync(workflowKey, KeyPrefix + upload.Id.ToString("N"), correlationId ?? upload.Id.ToString("N"),
                new SubmitExecutionRequest(payload.RootElement), ct, startType: NodeCatalog.FileUpload, startNode: target.NodeId);
        }
        catch (DbUpdateException)
        {
            // The same file was uploaded to this workflow at the same moment and that upload won (unique index on workflow + SHA-256):
            // nothing of this one was saved; answer with the winner's run.
            db.ChangeTracker.Clear();
            if (await FindDuplicateAsync(target, sha256, CancellationToken.None) is { } winner)
            {
                return winner;
            }

            throw;
        }

        if (!submitted.IsSuccess)
        {
            // Nothing was saved: let go of the staged row and its audit entry so a later save cannot pick them up.
            db.Uploads.Remove(upload);
            db.AuditEntries.Remove(audit);
            return submitted;
        }

        // The run is already committed and queued: linking the row to it is best effort and never turns the upload into an error.
        // The link can always be recovered by the run key upload:<id:N> (the Worker repairs it when it takes the file).
        var executionId = submitted.Value!.Execution.ExecutionId;
        upload.AttachExecution(executionId);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // any failure here must not undo an accepted upload; logged with ids only
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            foreach (var entry in db.ChangeTracker.Entries<Upload>().Where(e => ReferenceEquals(e.Entity, upload)).ToList())
            {
                entry.State = EntityState.Detached; // a later save in this scope must not retry it
            }

            LogAttachFailed(logger, upload.Id, executionId, ex.GetType().Name);
        }

        return submitted;
    }

    /// <summary>
    /// An uploaded ZIP (ADR 0072), in order: the workflow takes uploads and lists ZIP; the ZIP is within the size limit and starts like one; the same ZIP
    /// was not uploaded to this workflow before (its runs are answered, not created). Then it is read in memory (<see cref="Ingestion.ZipPackage"/>), every
    /// file inside is checked against the other listed types and the same size limit (one refused file refuses the ZIP, unless the step skips such
    /// files), and each accepted file is staged as its own upload and starts its own run, exactly as if it had been uploaded alone. The ZIP is not kept.
    /// </summary>
    public async Task<Result<ZipUploadDto>> AcceptZipAsync(string workflowKey, string fileName, byte[] content, string? correlationId, CancellationToken ct, string? start = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = await FindTargetAsync(workflowKey, start, ct);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var problem = content.LongLength > target.MaxBytes ? TooLarge(target.MaxBytes) : UploadRules.Check(fileName, content, target.Types);
        var format = Ingestion.ArchiveFormats.Of(fileName);
        if (problem is null && format is null)
        {
            problem = new("upload.type_not_allowed", "This kind of file is not accepted here.");
        }

        if (problem is not null)
        {
            await RejectAsync(target.WorkflowId, workflowKey, problem.Code, ct);
            return ToError(problem);
        }

        var zipSha256 = DocumentKeys.Sha256Hex(content);
        if (await FindZipDuplicateAsync(target, zipSha256, ct) is { } duplicate)
        {
            return duplicate;
        }

        var noun = Ingestion.ArchiveFormats.Noun(format!.Value);
        var (entries, zipProblem) = Ingestion.ArchivePackage.Unpack(format.Value, content, new Ingestion.ZipLimits(target.MaxBytes), archives);
        if (entries is null)
        {
            await RejectAsync(target.WorkflowId, workflowKey, zipProblem!.Code, ct);
            return ToError(new UploadProblem(zipProblem.Code, zipProblem.Message));
        }

        var inside = UploadRules.InsideZip(target.Types);
        var accepted = new List<(Ingestion.ZipEntryFile Entry, UploadType Type)>();
        var skipped = 0;
        foreach (var entry in entries)
        {
            var entryProblem = Ingestion.ArchiveFormats.IsArchiveName(entry.Name) ? new UploadProblem("upload.type_not_allowed", "") : UploadRules.Check(entry.Name, entry.Content, inside);
            if (entryProblem is null)
            {
                accepted.Add((entry, UploadRules.Match(entry.Name, inside)!));
            }
            else if (target.SkipBadZipEntries)
            {
                skipped++;
            }
            else
            {
                var refused = new UploadProblem("zip.entry_refused", $"File {entry.Number} in the {noun} isn't accepted ({entryProblem.Code}); nothing in the {noun} was run.");
                await RejectAsync(target.WorkflowId, workflowKey, refused.Code, ct);
                return ToError(refused);
            }
        }

        if (accepted.Count == 0)
        {
            var none = new UploadProblem("zip.no_entries", $"No file in the {noun} is of a type this workflow accepts.");
            await RejectAsync(target.WorkflowId, workflowKey, none.Code, ct);
            return ToError(none);
        }

        var now = clock.GetUtcNow();
        var zipName = StoredName(fileName, Ingestion.ArchiveFormats.Extension(format.Value));
        var staged = new List<(Upload Upload, byte[] Content, UploadType Type)>();
        for (var i = 0; i < accepted.Count; i++)
        {
            var (entry, type) = accepted[i];
            var upload = Upload.StageZipEntry(target.WorkflowId, StoredName(entry.Name, type.Extension), type.Extension, type.ContentType, entry.Content, entry.Sha256,
                user.Id, now, zipSha256, i + 1, target.NodeId);
            staged.Add((upload, entry.Content, type));
            db.Uploads.Add(upload);
            db.AuditEntries.Add(AuditEntry.Record(Actions.FileUploaded, EntityType, upload.Id.ToString(), user.Id, user.Name, now,
                JsonSerializer.Serialize(new { uploadId = upload.Id, workflowKey, fileName = upload.FileName, size = upload.Size, sha256 = upload.Sha256, zipSha256, zipNumber = i + 1 }),
                Activity.Current?.TraceId.ToHexString()));
        }

        db.AuditEntries.Add(AuditEntry.Record(Ingestion.ZipInput.UnpackedAction, "Workflow", target.WorkflowId.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new
            {
                workflowKey, input = NodeCatalog.FileUpload, sha256 = zipSha256, size = content.LongLength, format = Ingestion.ArchiveFormats.Code(format.Value), entries = accepted.Count, skipped,
                unpackedBytes = entries.Sum(e => e.Content.LongLength),
            }),
            Activity.Current?.TraceId.ToHexString()));

        // The first submission's SaveChanges commits every staged file and the audit entries together with the first run; the unique index on
        // (workflow, ZIP hash, number) makes a second upload of the same ZIP at the same moment fail there, before any run of its own exists.
        var submissions = new List<SubmissionDto>(staged.Count);
        for (var i = 0; i < staged.Count; i++)
        {
            var (upload, bytes, type) = staged[i];
            Result<Submission> submitted;
            try
            {
                using var payload = Payload(upload, bytes, type, Ingestion.ZipInput.ZipField(zipName, upload.FileName, i + 1, staged.Count, format.Value));
                submitted = await executions.SubmitAsync(workflowKey, KeyPrefix + upload.Id.ToString("N"), correlationId ?? upload.Id.ToString("N"),
                    new SubmitExecutionRequest(payload.RootElement), ct, startType: NodeCatalog.FileUpload, startNode: target.NodeId);
            }
            catch (DbUpdateException) when (i == 0)
            {
                db.ChangeTracker.Clear();
                if (await FindZipDuplicateAsync(target, zipSha256, CancellationToken.None) is { } winner)
                {
                    return winner;
                }

                throw;
            }

            if (!submitted.IsSuccess)
            {
                if (i == 0)
                {
                    db.ChangeTracker.Clear(); // nothing was saved: the staged files and audit entries must not be picked up by a later save
                }

                return submitted.Error!;
            }

            upload.AttachExecution(submitted.Value!.Execution.ExecutionId);
            submissions.Add(submitted.Value.Execution);
        }

        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // the runs are committed and queued; a failed link is recovered by the run key, as for one file
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            db.ChangeTracker.Clear();
            LogAttachFailed(logger, staged[0].Upload.Id, submissions[0].ExecutionId, ex.GetType().Name);
        }

        return new ZipUploadDto(submissions, Created: true);
    }

    /// <summary>The runs of an earlier upload of the same ZIP to this step (or to one the workflow no longer has); files whose upload expired before a run took them are deleted first.</summary>
    private async Task<Result<ZipUploadDto>?> FindZipDuplicateAsync(Target target, string zipSha256, CancellationToken ct)
    {
        var (workflowId, siblings) = (target.WorkflowId, target.Siblings);
        var rows = await db.Uploads.AsNoTracking()
            .Where(u => u.WorkflowId == workflowId && u.Kind == UploadKind.ZipEntry && u.ZipSha256 == zipSha256 && !siblings.Contains(u.StartNodeId))
            .OrderBy(u => u.ZipNumber)
            .Select(u => new { u.Id, u.Status })
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return null;
        }

        if (rows.All(r => r.Status == UploadStatus.Expired))
        {
            // As for one file: an upload no run took in time may be sent again; it starts new runs.
            var expired = rows.Select(r => r.Id).ToList();
            await db.Uploads.Where(u => expired.Contains(u.Id)).ExecuteDeleteAsync(ct);
            return null;
        }

        var keys = rows.Select(r => KeyPrefix + r.Id.ToString("N")).ToList();
        var runs = await db.Executions.AsNoTracking()
            .Where(e => e.WorkflowId == workflowId && keys.Contains(e.IdempotencyKey))
            .Select(e => new { e.Id, e.Status, e.WorkflowKey, e.WorkflowVersionNumber, e.CorrelationId, e.IdempotencyKey })
            .ToListAsync(ct);
        if (runs.Count > 0)
        {
            var byKey = runs.ToDictionary(r => r.IdempotencyKey, StringComparer.Ordinal);
            return new ZipUploadDto(
                [.. keys.Where(byKey.ContainsKey).Select(k => byKey[k]).Select(r => new SubmissionDto(r.Id, r.Status.ToString(), r.WorkflowKey, r.WorkflowVersionNumber, r.CorrelationId))],
                Created: false);
        }

        // Rows without runs can't be written by this service (the first run commits with them); treat them like expired ones.
        var ids = rows.Select(r => r.Id).ToList();
        await db.Uploads.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync(ct);
        return null;
    }

    /// <summary>Ids and the exception type only: never the file name, content or the exception message (it may quote values).</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "Linking upload {UploadId} to execution {ExecutionId} failed ({ErrorType}); the run is queued and the link is recovered by its key")]
    private static partial void LogAttachFailed(ILogger logger, Guid uploadId, Guid executionId, string errorType);

    private sealed record Target(Guid WorkflowId, IReadOnlyList<UploadType> Types, long MaxBytes, AppError? Error = null, bool SkipBadZipEntries = false)
    {
        public string NodeId { get; init; } = "";

        /// <summary>The workflow's other File upload steps: a file uploaded to one of them is no duplicate here (ADR 0095).</summary>
        public IReadOnlyList<string> Siblings { get; init; } = [];
    }

    /// <summary>
    /// The workflow and the settings of its File upload step <paramref name="start"/> (a node id; needed only when it has several, ADR 0095), or why it
    /// does not take uploads.
    /// </summary>
    private async Task<Target> FindTargetAsync(string workflowKey, string? start, CancellationToken ct)
    {
        var workflow = await db.Workflows.AsNoTracking().Include(w => w.Versions).SingleOrDefaultAsync(w => w.Key == workflowKey, ct);
        if (workflow is null)
        {
            return new(Guid.Empty, [], 0, AppError.NotFound("workflow.not_found", $"Workflow '{workflowKey}' was not found."));
        }

        if (!workflow.IsActive)
        {
            return NotAvailable(workflowKey, "is inactive");
        }

        if (workflow.LatestPublished is not { } version)
        {
            return NotAvailable(workflowKey, "has no published version");
        }

        var steps = ReadSteps(version.Definition);
        StartStep step;
        if (!string.IsNullOrEmpty(start))
        {
            if (steps.Find(s => s.NodeId == start) is not { } named)
            {
                return NotAvailable(workflowKey, "does not start with that File upload step");
            }

            step = named;
        }
        else if (steps.Count(s => s.Reason is null) > 1)
        {
            var message = $"Workflow '{workflowKey}' has several File upload steps: say which one with 'start', one of {string.Join(", ", steps.Where(s => s.Reason is null).Select(s => $"'{s.NodeId}' ({s.Title})"))}.";
            return new(Guid.Empty, [], 0, new AppError(ErrorKind.Validation, "execution.start_required", message, new Dictionary<string, string[]> { ["start"] = [message] }));
        }
        else
        {
            step = steps.Find(s => s.Reason is null) ?? steps.FirstOrDefault() ?? new("", "", [], default, "does not start with a File upload step");
        }

        if (step.Reason is not null)
        {
            return NotAvailable(workflowKey, step.Reason);
        }

        return new(workflow.Id, step.Types, UploadRules.MaxBytes(Text(step.Config, "maxSize") ?? "", options.Value.CeilingBytes),
            SkipBadZipEntries: Text(step.Config, "zipBadEntries") == Ingestion.ZipSettings.BadEntriesSkip)
        {
            NodeId = step.NodeId,
            Siblings = [.. steps.Where(s => s.NodeId != step.NodeId).Select(s => s.NodeId)],
        };
    }

    /// <summary>
    /// The File upload steps of a published definition a person can upload to (for signed-in staff, accepting at least one type): the same test the
    /// upload endpoint applies (the workflow must also be active). Used for <c>uploads</c> on the workflow list.
    /// </summary>
    public static IReadOnlyList<UploadInputDto> StaffUploads(string definition) =>
        [.. ReadSteps(definition).Where(s => s.Reason is null).Select(s => new UploadInputDto(s.Title, s.NodeId))];

    private sealed record StartStep(string NodeId, string Title, IReadOnlyList<UploadType> Types, JsonElement Config, string? Reason);

    /// <summary>Every File upload step of the definition (ADR 0095), with why it takes no upload.</summary>
    private static List<StartStep> ReadSteps(string definition) =>
        [.. (WorkflowDefinitionParser.Parse(definition).Definition?.Nodes ?? []).Where(n => n.Type == NodeCatalog.FileUpload).Select(ReadStep)];

    private static StartStep ReadStep(WorkflowNode node)
    {
        if (Text(node.Config, "who") != "staff")
        {
            return new(node.Id, node.Title, [], default, "lets someone other than signed-in staff upload, which Verso does not support");
        }

        var types = UploadRules.ParseAccept(Text(node.Config, "accept") ?? "");
        return types.Count == 0 ? new(node.Id, node.Title, [], default, "accepts no file types") : new(node.Id, node.Title, types, node.Config, null);
    }

    private static Target NotAvailable(string workflowKey, string reason) =>
        new(Guid.Empty, [], 0, AppError.Conflict("upload.not_available", $"Workflow '{workflowKey}' {reason}, so files cannot be uploaded to it."));

    private static string? Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// The run of an earlier upload of the same bytes to this step (or to one the workflow no longer has), answered as not created. An expired upload
    /// (its run failed with <c>upload.expired</c>) is deleted instead, so the file can be uploaded again as a new run; a taken one still counts.
    /// </summary>
    private async Task<Result<Submission>?> FindDuplicateAsync(Target target, string sha256, CancellationToken ct)
    {
        var (workflowId, siblings) = (target.WorkflowId, target.Siblings);
        var existing = await db.Uploads.AsNoTracking()
            .Where(u => u.WorkflowId == workflowId && u.Sha256 == sha256 && u.Kind == UploadKind.Run && !siblings.Contains(u.StartNodeId))
            .Select(u => new { u.Id, u.Status })
            .ToListAsync(ct);
        if (existing.Count == 0)
        {
            return null;
        }

        var keys = existing.Where(u => u.Status != UploadStatus.Expired).Select(u => KeyPrefix + u.Id.ToString("N")).ToList();
        var run = await db.Executions.AsNoTracking()
            .Where(e => e.WorkflowId == workflowId && keys.Contains(e.IdempotencyKey))
            .OrderBy(e => e.SubmittedAt)
            .Select(e => new { e.Id, e.Status, e.WorkflowKey, e.WorkflowVersionNumber, e.CorrelationId })
            .FirstOrDefaultAsync(ct);
        if (run is not null)
        {
            return new Submission(new SubmissionDto(run.Id, run.Status.ToString(), run.WorkflowKey, run.WorkflowVersionNumber, run.CorrelationId), Created: false);
        }

        // A row without its run cannot be written by this service (both commit together); treat it like an expired one.
        var ids = existing.Select(u => u.Id).ToList();
        await db.Uploads.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync(ct);
        return null;
    }

    private async Task RejectAsync(Guid workflowId, string workflowKey, string rule, CancellationToken ct)
    {
        db.AuditEntries.Add(AuditEntry.Record(
            Actions.FileUploadRejected, "Workflow", workflowId.ToString(), user.Id, user.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { workflowKey, rule }), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The name kept and shown: the last part of what the browser sent (no folders), its own extension replaced by the accepted
    /// type's (so <c>photo.jpeg</c> becomes <c>photo.jpg</c>, never <c>photo.jpeg.jpg</c>), then sanitised.
    /// </summary>
    internal static string StoredName(string raw, string extension)
    {
        var name = raw ?? "";
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var dot = name.LastIndexOf('.');
        return UploadRules.SafeFileName(dot >= 0 ? name[..dot] : name, extension);
    }

    /// <summary>
    /// <c>{ "upload": { id, fileName, contentType, size, sha256 } }</c>, plus <c>"content"</c> with the text of an XML, CSV, TXT or JSON
    /// file (UTF-8 without byte-order mark, trimmed, as Folder input does), or the CSV text of an Excel workbook's first sheet (ADR 0063),
    /// when the whole payload stays within the data limit.
    /// A file of more than 3 bytes per allowed character cannot fit (a UTF-8 character is at most 3 bytes per UTF-16 character),
    /// so its text is never decoded: a 25 MB CSV costs no extra memory here.
    /// </summary>
    internal static JsonDocument Payload(Upload upload, byte[] content, UploadType type, JsonObject? zip = null, JsonObject? sharePoint = null)
    {
        ArgumentNullException.ThrowIfNull(upload);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(type);
        var reference = new JsonObject
        {
            ["id"] = upload.Id,
            ["fileName"] = upload.FileName,
            ["contentType"] = upload.ContentType,
            ["size"] = upload.Size,
            ["sha256"] = upload.Sha256,
        };

        if (type.Extension == Ingestion.ExcelWorkbook.Extension && Ingestion.ExcelWorkbook.ToCsv(content).Csv is { } csv)
        {
            // ADR 0063: the first sheet as CSV text, for a Parse step, when it fits the data limit (as for a CSV file).
            var withSheet = WithSource(new JsonObject { ["upload"] = reference.DeepClone(), ["content"] = csv }, zip, sharePoint).ToJsonString(PayloadJson);
            if (withSheet.Length <= ExecutionService.MaxDataChars)
            {
                return JsonDocument.Parse(withSheet);
            }
        }
        else if (Ingestion.FlatTextFile.IsFlatName(type.Extension) && content.LongLength <= 3L * ExecutionService.MaxDataChars)
        {
            // ADR 0069: a .txt / .dat file untrimmed, as text when it is UTF-8, else as base64, with a marker saying which.
            if (Ingestion.FlatTextFile.Fields(content) is { } fields)
            {
                fields["upload"] = reference.DeepClone();
                var withFlat = WithSource(fields, zip, sharePoint).ToJsonString(PayloadJson);
                if (withFlat.Length <= ExecutionService.MaxDataChars)
                {
                    return JsonDocument.Parse(withFlat);
                }
            }
        }
        else if (type.IsText && content.LongLength <= 3L * ExecutionService.MaxDataChars)
        {
            var bytes = content.AsSpan();
            if (bytes.StartsWith<byte>([0xEF, 0xBB, 0xBF]))
            {
                bytes = bytes[3..];
            }

            var withText = WithSource(new JsonObject { ["upload"] = reference.DeepClone(), ["content"] = Utf8.GetString(bytes).Trim() }, zip, sharePoint).ToJsonString(PayloadJson);
            if (withText.Length <= ExecutionService.MaxDataChars)
            {
                return JsonDocument.Parse(withText);
            }
        }

        return JsonDocument.Parse(WithSource(new JsonObject { ["upload"] = reference }, zip, sharePoint).ToJsonString(PayloadJson));
    }

    /// <summary>Adds <c>zip: { name, entry, number, of }</c> for a file of an uploaded ZIP (ADR 0072), or <c>sharepoint: { … }</c> for a file read from SharePoint (ADR 0097).</summary>
    private static JsonObject WithSource(JsonObject payload, JsonObject? zip, JsonObject? sharePoint)
    {
        if (zip is not null)
        {
            payload[Ingestion.ZipInput.ReservedKey] = zip.DeepClone();
        }

        if (sharePoint is not null)
        {
            payload[SharePoint.SharePointFolderPolling.DataKey] = sharePoint.DeepClone();
        }

        return payload;
    }
}
