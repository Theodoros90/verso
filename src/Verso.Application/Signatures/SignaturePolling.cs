using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Domain;
using Verso.Domain.Audit;
using Verso.Domain.Documents;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;

namespace Verso.Application.Signatures;

/// <summary>
/// The Worker's follow-up of sent envelopes (ADR 0042, point 4). Each open request whose next check is due is asked for its status, at most once per
/// <see cref="SignaturePollingOptions.PollInterval"/> (DocuSign's rule). Completed: the combined signed PDF is stored as the step's document and the run
/// continues down <c>signed</c>. Declined or voided: <c>not-signed</c>. Still out past the due time: <c>not-signed</c> (<c>expired</c>). A check that fails is
/// tried again later; after <see cref="SignaturePollingOptions.GiveUpAfter"/> past the due time the run continues down <c>not-signed</c> (<c>unchecked</c>).
/// Two resolutions of one run at once are settled by the execution's concurrency check. Nothing about the signers is read or kept.
/// </summary>
public sealed partial class SignaturePolling(
    IVersoDbContext db, SignatureService signatures, IDocumentStore store, IExecutionJobs jobs, SignaturePollingOptions options, TimeProvider clock, ILogger<SignaturePolling> logger)
{
    public const string ActorId = "verso.signature-polling";
    public const string ActorName = "Verso Worker (e-signature)";

    /// <summary>One pass: checks the due requests. Returns how many runs it resumed.</summary>
    public async Task<int> PollAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = await db.SignatureRequests.AsNoTracking().Where(r => r.ResolvedAt == null && r.NextCheckAt <= now)
            .OrderBy(r => r.NextCheckAt).Take(SignaturePollingOptions.Batch).Select(r => r.Id).ToListAsync(ct);
        var resumed = 0;
        foreach (var id in due)
        {
            try
            {
                if (await CheckAsync(id, ct) is { } executionId)
                {
                    Dispatch(executionId);
                    resumed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                LogCheckFailed(logger, id, ex); // the request stays open; the next pass tries again
            }
        }

        return resumed;
    }

    /// <summary>Removes requests resolved more than <see cref="SignaturePollingOptions.ResolvedRetention"/> ago.</summary>
    public Task<int> CleanUpAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - SignaturePollingOptions.ResolvedRetention;
        return db.SignatureRequests.Where(r => r.ResolvedAt != null && r.ResolvedAt < before).ExecuteDeleteAsync(ct);
    }

    private async Task<Guid?> CheckAsync(Guid requestId, CancellationToken ct)
    {
        var request = await db.SignatureRequests.SingleOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null || request.ResolvedAt is not null)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var status = await signatures.StatusAsync(request.ConnectionKey, request.EnvelopeId, ct);
        if (!status.Ok)
        {
            return await CheckFailedAsync(request, status.Code!, now, ct);
        }

        switch (status.Status)
        {
            case "completed":
                var signed = await signatures.DownloadAsync(request.ConnectionKey, request.EnvelopeId, ct);
                if (!signed.Ok)
                {
                    return await CheckFailedAsync(request, signed.Code!, now, ct);
                }

                return await ResolveAsync(request, RequestSignatureStep.SignedPort, "completed", signed.Content, now, ct);
            case "declined" or "voided" or "deleted":
                return await ResolveAsync(request, RequestSignatureStep.NotSigned, status.Status, null, now, ct);
            default:
                if (now >= request.DueAt)
                {
                    return await ResolveAsync(request, RequestSignatureStep.NotSigned, "expired", null, now, ct);
                }

                request.Checked(now, Next(now, request.DueAt));
                await db.SaveChangesAsync(ct);
                return null;
        }
    }

    /// <summary>A check that failed: tried again later, or, long past the due time, the run continues as unchecked.</summary>
    private async Task<Guid?> CheckFailedAsync(SignatureRequest request, string code, DateTimeOffset now, CancellationToken ct)
    {
        if (now >= request.DueAt + SignaturePollingOptions.GiveUpAfter)
        {
            return await ResolveAsync(request, RequestSignatureStep.NotSigned, "unchecked", null, now, ct, code);
        }

        LogStatusUnavailable(logger, request.Id, code);
        request.CheckFailed(code, now, now + options.PollInterval);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>The next check: one interval on, but once at the due time so an envelope still out is resolved then.</summary>
    private DateTimeOffset Next(DateTimeOffset now, DateTimeOffset dueAt)
    {
        var next = now + options.PollInterval;
        return now < dueAt && next > dueAt ? dueAt : next;
    }

    /// <summary>
    /// Resolves one request and saves. Returns its run's id when the run was waiting and now continues by <paramref name="port"/>; null when the run no
    /// longer waited (only the request is closed) or another change got there first (nothing changed).
    /// </summary>
    private async Task<Guid?> ResolveAsync(SignatureRequest request, string port, string envelopeStatus, byte[]? signedPdf, DateTimeOffset now, CancellationToken ct, string? lastError = null)
    {
        var execution = await db.Executions.Include(e => e.Steps).SingleOrDefaultAsync(e => e.Id == request.ExecutionId, ct);
        var step = execution?.Steps.SingleOrDefault(s => s.NodeId == request.NodeId && s.Iteration == request.Iteration);
        var resumes = false;
        if (execution is { Status: ExecutionStatus.AwaitingApproval } && step is { Status: StepStatus.Waiting })
        {
            var result = JsonNode.Parse(step.Result ?? "{}") as JsonObject ?? [];
            result["envelopeStatus"] = envelopeStatus;
            result["resolvedAt"] = now;
            if (lastError is not null)
            {
                result["lastError"] = lastError;
            }

            Document? document = null;
            if (signedPdf is not null)
            {
                document = await StoreSignedAsync(execution, request, result, signedPdf, now, ct);
                result["signedDocument"] = new JsonObject
                {
                    ["documentId"] = document.Id, ["fileName"] = document.FileName, ["sizeBytes"] = document.SizeBytes, ["sha256"] = document.Sha256,
                };
            }

            try
            {
                execution.Decide(request.NodeId, request.Iteration, port, result.ToJsonString(), now);
                db.ExecutionEvents.Add(ExecutionEvent.Record(execution.Id, ExecutionEventTypes.SignatureResolved, now, request.NodeId,
                    JsonSerializer.Serialize(new { output = port, status = envelopeStatus, iteration = request.Iteration > 0 ? request.Iteration : (int?)null })));
                db.AuditEntries.Add(AuditEntry.Record(
                    ExecutionService.Actions.SignatureRequestCompleted, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
                    JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = request.NodeId, iteration = request.Iteration, connection = request.ConnectionKey, envelopeId = request.EnvelopeId, status = envelopeStatus, documentId = document?.Id }),
                    execution.CorrelationId));
                resumes = true;
            }
            catch (DomainRuleException)
            {
                // The step can no longer be decided: only the request is closed.
            }
        }

        request.Resolve(now);
        try
        {
            await db.SaveChangesAsync(ct);
            return resumes ? request.ExecutionId : null;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); // the engine or an operator changed the run first: the next pass looks again
            return null;
        }
    }

    /// <summary>
    /// The signed PDF as this step's document, written to its staging key. The row is saved with the resolution in one transaction, so a row that already
    /// exists belongs to a resolution that was saved: it is kept and its file is not written again (a second download can differ byte for byte).
    /// </summary>
    private async Task<Document> StoreSignedAsync(Execution execution, SignatureRequest request, JsonObject result, byte[] content, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Documents.SingleOrDefaultAsync(d => d.ExecutionId == execution.Id && d.NodeId == request.NodeId && d.Iteration == request.Iteration, ct) is { } existing)
        {
            return existing;
        }

        var key = DocumentKeys.Staging(execution.Id, request.NodeId, request.Iteration, DocumentNames.Pdf);
        await store.WriteAsync(key, content, ct);
        var sha256 = DocumentKeys.Sha256Hex(content);
        var original = result["documentName"]?.GetValue<string>() ?? "document";
        var baseName = Path.GetFileNameWithoutExtension(original);
        var document = Document.Generate(
            execution.Id, request.NodeId, templateVersionId: null, DocumentNames.FileName(baseName + "-signed", DocumentNames.Pdf), content.LongLength,
            sha256, store.Provider, key, now, iteration: request.Iteration, contentType: Document.PdfContentType);
        db.Documents.Add(document);
        return document;
    }

    private void Dispatch(Guid executionId)
    {
        try
        {
            jobs.Enqueue(executionId);
        }
#pragma warning disable CA1031 // any queueing failure is recovered by the dispatcher
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogEnqueueFailed(logger, executionId, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Checking signature request {RequestId} failed; it stays open and is checked again")]
    private static partial void LogCheckFailed(ILogger logger, Guid requestId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Signature request {RequestId}: the envelope's status could not be read ({Code}); checked again later")]
    private static partial void LogStatusUnavailable(ILogger logger, Guid requestId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queueing execution {ExecutionId} after a signature request was resolved failed; the dispatcher will queue it")]
    private static partial void LogEnqueueFailed(ILogger logger, Guid executionId, Exception exception);
}
