using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;
using Verso.Application.Workflows;
using Verso.Domain.Audit;

namespace Verso.Application.Executions;

/// <summary>
/// The run's document for a Human review (ADR 0029): the file the workflow's File upload or Email inbox trigger copied into the document store, read back
/// for the person deciding the review, so they can compare the values with it. Only someone who may decide the review (its reviewer role, or an
/// administrator) may open it; the bytes are checked against the staged file's recorded SHA-256; each opening is audited. No storage key, path or value
/// ever leaves this service.
/// </summary>
public sealed class ReviewDocumentService(IVersoDbContext db, IDocumentStore store, ICurrentUser user, TimeProvider clock)
{
    public async Task<Result<DocumentContent>> OpenAsync(Guid id, string nodeId, int iteration, CancellationToken ct)
    {
        var execution = await db.Executions.Include(e => e.Steps).AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);
        var step = execution?.Steps.SingleOrDefault(s => s.NodeId == nodeId && s.Iteration == iteration && s.NodeType == NodeCatalog.HumanReviewStep);
        if (execution is null || step is null)
        {
            return AppError.NotFound("review.not_found", $"Execution {id} has no review step '{nodeId}'.");
        }

        var request = step.Result is null ? null : JsonNode.Parse(step.Result) as JsonObject;
        var reviewer = request?["reviewer"]?.GetValue<string>() ?? Approval.DefaultApprover;
        if (!Approval.CanDecide(user, reviewer))
        {
            var label = Approval.Approvers.TryGetValue(reviewer, out var entry) ? entry.Label.ToLowerInvariant() : reviewer;
            return new AppError(ErrorKind.Forbidden, "forbidden", $"This review's document is for {label} (or an administrator).");
        }

        // The trigger is the run's first step; its id and type say where the Worker staged the file (ADR 0023 / 0024).
        var trigger = execution.Steps.Where(s => NodeCatalog.GivesUploadedFile(s.NodeType) || s.NodeType is NodeCatalog.EmailInbox or NodeCatalog.FormSubmission).OrderBy(s => s.Sequence).FirstOrDefault();
        (string Key, string Sha256, string Extension, string FileName)? file = null;
        if (request?[FetchedStoredFile.ReviewKey] is JsonObject fetched)
        {
            // ADR 0097, ADR 0098: the values under review were read from a file a step fetched during the run.
            var (fetchedBy, item) = (fetched["nodeId"]?.GetValue<string>(), fetched["iteration"]?.GetValue<int>() ?? 0);
            if (execution.Steps.SingleOrDefault(s => s.NodeId == fetchedBy && s.Iteration == item && NodeCatalog.FetchesFile(s.NodeType)) is { } source
                && FetchedStoredFile.Read(source) is { } stored)
            {
                file = (stored.Key(execution.Id), stored.Sha256, stored.Extension, stored.FileName);
            }
        }
        else if (trigger is not null && NodeCatalog.GivesUploadedFile(trigger.NodeType) && execution.IdempotencyKey.StartsWith(Uploads.UploadService.KeyPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(execution.IdempotencyKey[Uploads.UploadService.KeyPrefix.Length..], "N", out var uploadId))
        {
            var upload = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(u => u.Id == uploadId && u.WorkflowId == execution.WorkflowId, ct);
            if (upload is not null)
            {
                file = (DocumentKeys.Staging(execution.Id, trigger.NodeId, 0, upload.Extension), upload.Sha256, upload.Extension, upload.FileName);
            }
        }
        else if (trigger?.NodeType == NodeCatalog.EmailInbox)
        {
            var position = Math.Clamp(request?["attachment"]?.GetValue<int>() ?? 1, 1, ExtractFieldsStep.MaxAttachment);
            var attachments = await db.MailAttachments.AsNoTracking()
                .Where(a => a.WorkflowId == execution.WorkflowId && a.RunKey == execution.IdempotencyKey)
                .OrderBy(a => a.Position).ToListAsync(ct);
            if (attachments.Count >= position)
            {
                var row = attachments[position - 1];
                file = (DocumentKeys.Staging(execution.Id, $"{trigger.NodeId}-a{row.Position}", 0, row.Extension), row.Sha256, row.Extension, row.FileName);
            }
        }
        else if (trigger?.NodeType == NodeCatalog.FormSubmission)
        {
            // ADR 0070: the n-th file the run's form took.
            var position = Math.Clamp(request?["attachment"]?.GetValue<int>() ?? 1, 1, ExtractFieldsStep.MaxAttachment);
            var upload = await db.Uploads.AsNoTracking()
                .SingleOrDefaultAsync(u => u.ExecutionId == execution.Id && u.Kind == Domain.Ingestion.UploadKind.FormFile && u.Position == position, ct);
            if (upload is not null)
            {
                file = (DocumentKeys.Staging(execution.Id, ExecutionEngine.FormFileNode(trigger.NodeId, position), 0, upload.Extension), upload.Sha256, upload.Extension, upload.FileName);
            }
        }

        if (file is not { } found)
        {
            return AppError.NotFound("review.no_document", "This run has no document to show (it did not start from a File upload, a SharePoint, Azure Blob or Amazon S3 file, an Email inbox attachment or a form with a file).");
        }

        var bytes = await store.ReadAsync(found.Key, ct);
        if (bytes is null)
        {
            return AppError.NotFound("review.document_missing", "The run's document is no longer in the store.");
        }

        if (DocumentKeys.Sha256Hex(bytes) != found.Sha256)
        {
            return AppError.Conflict("storage.integrity", "The stored copy of the run's document doesn't match its recorded SHA-256.");
        }

        var contentType = Uploads.UploadRules.Types.Values.FirstOrDefault(t => t.Extension == found.Extension)?.ContentType ?? "application/octet-stream";
        var now = clock.GetUtcNow();
        db.AuditEntries.Add(AuditEntry.Record(ExecutionService.Actions.ReviewDocumentOpened, ExecutionService.EntityType, execution.Id.ToString(), user.Id, user.Name, now,
            System.Text.Json.JsonSerializer.Serialize(new { nodeId, fileName = found.FileName, iteration }), execution.CorrelationId));
        await db.SaveChangesAsync(ct);
        return new DocumentContent(found.FileName, contentType, bytes);
    }
}
