using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.Uploads;

/// <summary>A form file as staged (ADR 0070): the answer the dialog puts under the file field's path.</summary>
public sealed record FormFileDto(Guid Id, string FileName, string ContentType, long Size, string Sha256);

/// <summary>
/// A file answer of a staff form (ADR 0070), uploaded before the form is sent. In order: the workflow exists, is active and its latest published version
/// starts with a Form submission step for signed-in staff that has a file field named <c>field</c> (its path, or <c>section.path</c>); the file is within
/// the field's size and passes <see cref="UploadRules.Check"/> for its types. Then the bytes are staged in <c>ingestion.Uploads</c> as a form file with
/// the <c>FormFileUploaded</c> audit entry. No run starts: the form's run takes the file when its step checks the answers.
/// </summary>
public sealed class FormFileService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IOptions<UploadOptions> options)
{
    public static class Actions
    {
        /// <summary><c>{ uploadId, workflowKey, field, fileName (sanitised), size, sha256 }</c>, never content.</summary>
        public const string FormFileUploaded = "FormFileUploaded";

        /// <summary><c>{ workflowKey, field, rule }</c>.</summary>
        public const string FormFileRejected = "FormFileRejected";
    }

    private sealed record Target(Guid WorkflowId, IReadOnlyList<UploadType> Types, long MaxBytes, AppError? Error = null);

    /// <summary>The largest file the field takes, or why the workflow takes no file for it.</summary>
    public async Task<Result<long>> MaxBytesAsync(string workflowKey, string field, CancellationToken ct, string? start = null)
    {
        var target = await FindTargetAsync(workflowKey, field, start, ct);
        return target.Error is not null ? target.Error : target.MaxBytes;
    }

    /// <summary>The endpoint stopped reading a file over the field's limit: audited, answered with <c>upload.too_large</c>.</summary>
    public async Task<AppError> TooLargeAsync(string workflowKey, string field, CancellationToken ct, string? start = null)
    {
        var target = await FindTargetAsync(workflowKey, field, start, ct);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var problem = TooLarge(target.MaxBytes);
        await RejectAsync(target.WorkflowId, workflowKey, field, problem.Code, ct);
        return ToError(problem);
    }

    public async Task<Result<FormFileDto>> AcceptAsync(string workflowKey, string field, string fileName, byte[] content, CancellationToken ct, string? start = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = await FindTargetAsync(workflowKey, field, start, ct);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var problem = content.LongLength > target.MaxBytes ? TooLarge(target.MaxBytes) : UploadRules.Check(fileName, content, target.Types);
        if (problem is not null)
        {
            await RejectAsync(target.WorkflowId, workflowKey, field, problem.Code, ct);
            return ToError(problem);
        }

        var type = UploadRules.Match(fileName, target.Types)!;
        var sha256 = DocumentKeys.Sha256Hex(content);
        var now = clock.GetUtcNow();
        var upload = Upload.StageFormFile(target.WorkflowId, UploadService.StoredName(fileName, type.Extension), type.Extension, type.ContentType, content, sha256, user.Id, now);
        db.Uploads.Add(upload);
        db.AuditEntries.Add(AuditEntry.Record(Actions.FormFileUploaded, UploadService.EntityType, upload.Id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { uploadId = upload.Id, workflowKey, field, fileName = upload.FileName, size = upload.Size, sha256 }),
            Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);
        return new FormFileDto(upload.Id, upload.FileName, upload.ContentType, upload.Size, upload.Sha256);
    }

    private async Task<Target> FindTargetAsync(string workflowKey, string field, string? start, CancellationToken ct)
    {
        var workflow = await db.Workflows.AsNoTracking().Include(w => w.Versions).SingleOrDefaultAsync(w => w.Key == workflowKey, ct);
        if (workflow is null)
        {
            return new(Guid.Empty, [], 0, AppError.NotFound("workflow.not_found", $"Workflow '{workflowKey}' was not found."));
        }

        if (!workflow.IsActive || workflow.LatestPublished is not { } version)
        {
            return NotAvailable(workflowKey, field);
        }

        // The staff form named by its step (needed only when the workflow has several, ADR 0095).
        var forms = (WorkflowDefinitionParser.Parse(version.Definition).Definition?.Nodes ?? [])
            .Where(n => n.Type == NodeCatalog.FormSubmission && (string.IsNullOrEmpty(start) || n.Id == start)
                        && FormSubmissionStep.Access(n.Config) == FormSubmissionStep.AccessStaff && !FormSubmissionStep.Problems(n.Config).Any())
            .ToList();
        if (forms.Count > 1)
        {
            var message = $"Workflow '{workflowKey}' has several forms: say which one with 'start', one of {string.Join(", ", forms.Select(n => $"'{n.Id}' ({n.Title})"))}.";
            return new(Guid.Empty, [], 0, new AppError(ErrorKind.Validation, "execution.start_required", message, new Dictionary<string, string[]> { ["start"] = [message] }));
        }

        if (forms is not [var trigger])
        {
            return NotAvailable(workflowKey, field);
        }

        var file = FormSubmissionStep.Fields(trigger.Config).FirstOrDefault(f => f.Type == FormSubmissionStep.File && FormSubmissionStep.FileKey(f) == field);
        return file is null
            ? NotAvailable(workflowKey, field)
            : new(workflow.Id, FormSubmissionStep.FileTypes(file), UploadRules.MaxBytes(file.MaxSize, options.Value.CeilingBytes));
    }

    private static Target NotAvailable(string workflowKey, string field) =>
        new(Guid.Empty, [], 0, AppError.Conflict("upload.not_available", $"Workflow '{workflowKey}' has no published staff form with a file field '{field}'."));

    private static UploadProblem TooLarge(long maxBytes) =>
        new("upload.too_large", $"The file is larger than the largest file this field accepts ({maxBytes:N0} bytes).");

    private static AppError ToError(UploadProblem problem) =>
        new(ErrorKind.Validation, problem.Code, problem.Message, new Dictionary<string, string[]> { ["file"] = [problem.Message] });

    private async Task RejectAsync(Guid workflowId, string workflowKey, string field, string rule, CancellationToken ct)
    {
        db.AuditEntries.Add(AuditEntry.Record(Actions.FormFileRejected, "Workflow", workflowId.ToString(), user.Id, user.Name, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { workflowKey, field, rule }), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);
    }
}
