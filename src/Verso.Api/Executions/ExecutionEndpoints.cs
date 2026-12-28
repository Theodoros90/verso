using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Templates;
using Verso.Domain.Executions;

namespace Verso.Api.Executions;

/// <summary>Executions API (plan §5.3): submit, read, retry. Contract documented in docs/api.md.</summary>
public static class ExecutionEndpoints
{
    /// <summary>Request body cap for submissions; the data itself is limited to 1,000,000 characters.</summary>
    public const long MaxSubmitBodyBytes = 1_100_000;

    /// <summary>Request body cap for events: their data is limited to 16 KB.</summary>
    public const long MaxEventBodyBytes = 32_768;

    /// <summary>Rate-limit policy for submissions, per signed-in user (<c>Limits:SubmissionsPerMinute</c>).</summary>
    public const string SubmissionRateLimit = "submissions";

    /// <summary>On every answer to a submission that waited (ADR 0086): the run it is about.</summary>
    public const string ExecutionIdHeader = "Verso-Execution-Id";

    /// <summary><c>document</c> when the answer to a submission is the returned file and not a <c>Submission</c>.</summary>
    public const string ResultHeader = "Verso-Result";

    /// <summary>RFC 7240: the wait that was used, which can be shorter than the one asked for.</summary>
    public const string PreferenceApplied = "Preference-Applied";

    public static IEndpointRouteBuilder MapExecutionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/workflows/{key}/executions", async (
                    string key, SubmitExecutionRequest? request,
                    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                    [FromHeader(Name = CorrelationId.Header)] string? correlationId,
                    [FromHeader(Name = "Prefer")] string? prefer,
                    ExecutionService service, ReturnedDocumentService returned, WaitingPlaces places, ReturnDocumentOptions options, ICurrentUser user,
                    IHostApplicationLifetime lifetime, HttpContext http, CancellationToken ct) =>
            {
                // Without a caller-supplied id, the run carries the request's own correlation id (same one as in the logs).
                var result = await service.SubmitAsync(key, idempotencyKey, correlationId ?? CorrelationId.Get(http), request, ct);
                if (!result.IsSuccess)
                {
                    return result.Error!.ToProblem();
                }

                var submission = result.Value!;
                var location = $"/api/v1/executions/{submission.Execution.ExecutionId}";

                // ADR 0086: the caller asked to wait for the run to end. Without a free place, or for another user's run, the ordinary answer below.
                var wait = options.WaitFor(PreferHeader.WaitSeconds(prefer));
                if (wait > 0)
                {
                    using var place = places.TryTake(user.Id);
                    if (place is not null && await returned.WaitAsync(submission.Execution.ExecutionId, TimeSpan.FromSeconds(wait), lifetime.ApplicationStopping, ct) is { } run)
                    {
                        http.Response.Headers[PreferenceApplied] = string.Create(CultureInfo.InvariantCulture, $"wait={wait}");
                        return await WaitedAsync(run, submission.Execution with { Status = run.Status.ToString() }, location, returned, http, ct);
                    }
                }

                return submission.Created
                    ? Results.Accepted(location, submission.Execution)
                    : Results.Ok(submission.Execution);
            })
            .WithTags("Executions")
            .WithName("SubmitExecution")
            .RequireAuthorization(Policies.Operate)
            .RequireRateLimiting(SubmissionRateLimit)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSubmitBodyBytes))
            .Produces<SubmissionDto>(StatusCodes.Status202Accepted)
            .Produces<SubmissionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .WithDescription("With 'Prefer: wait=<seconds>' (ADR 0086) the answer is given when the run ends: 200 with the document its Return document step chose (header Verso-Result: document), 422 when it was rejected, 500 when it failed, 202 when it takes longer.");

        // An event for Wait for event steps (ADR 0036): resumes every run waiting for the same event and key; never kept for later.
        app.MapPost("/api/v1/events", async (ReceiveEventRequest? request, EventService service, CancellationToken ct) =>
                (await service.ReceiveAsync(request, ct)).ToResult())
            .WithTags("Executions")
            .WithName("ReceiveEvent")
            .RequireAuthorization(Policies.Operate)
            .RequireRateLimiting(SubmissionRateLimit)
            .WithMetadata(new RequestSizeLimitAttribute(MaxEventBodyBytes))
            .Produces<EventReceivedDto>()
            .ProducesValidationProblem();

        var group = app.MapGroup("/api/v1/executions").WithTags("Executions").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (
                    ExecutionQueries queries, CancellationToken ct,
                    string? workflow = null, string? status = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
                    string? correlationId = null, int page = 1, int pageSize = 25, bool includeTests = false) =>
                (await queries.ListAsync(new ExecutionFilter(workflow, status, from, to, correlationId, includeTests), page, pageSize, ct)).ToResult())
            .WithName("ListExecutions")
            .Produces<PageResult<ExecutionSummaryDto>>()
            .ProducesValidationProblem();

        group.MapGet("/{id:guid}/events", async (Guid id, ExecutionQueries queries, CancellationToken ct, long after = 0, int limit = ExecutionQueries.MaxEventsPerRead) =>
                (await queries.EventsAsync(id, after, limit, ct)).ToResult())
            .WithName("ListExecutionEvents")
            .Produces<IReadOnlyList<ExecutionEventDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/input", async (Guid id, ExecutionService service, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return (await service.InputAsync(id, ct)).ToResult();
            })
            .WithName("GetExecutionInput")
            .RequireAuthorization(Policies.ReadPayload)
            .Produces<ExecutionInputDto>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}", async (Guid id, ExecutionService service, CancellationToken ct) =>
                (await service.GetAsync(id, ct)).ToResult())
            .WithName("GetExecution")
            .Produces<ExecutionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // The document the run returns, for the system that submitted it (checked in the service); never cached, never sniffed (ADR 0086).
        group.MapGet("/{id:guid}/document", async (Guid id, ReturnedDocumentService service, HttpContext http, CancellationToken ct) =>
            {
                var result = await service.OpenAsync(id, direct: false, ct);
                return result.IsSuccess ? DocumentFile(result.Value!, http) : result.Error!.ToProblem();
            })
            .WithName("GetReturnedDocument")
            .RequireAuthorization(Policies.Operate)
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf", additionalContentTypes: ["application/vnd.openxmlformats-officedocument.wordprocessingml.document", "text/html", "application/zip", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "application/xml", "application/json", "text/csv", "text/plain"])
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone);

        group.MapPost("/{id:guid}/retry", async (Guid id, ExecutionService service, CancellationToken ct) =>
            {
                var result = await service.RetryAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/executions/{id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RetryExecution")
            .RequireAuthorization(Policies.Operate)
            .Produces<ExecutionDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // Decide a waiting Approval step. Open to every reader at the policy level: the step's approver role is checked in the service.
        group.MapPost("/{id:guid}/approvals/{nodeId}", async (Guid id, string nodeId, DecideApprovalRequest? request, ExecutionService service, CancellationToken ct) =>
            {
                var result = await service.DecideAsync(id, nodeId, request, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/executions/{id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("DecideApproval")
            .Produces<ExecutionDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // Decide a waiting Human review (ADR 0029): approve with corrected values, or decline. As for approvals, the reviewer role is checked in the service.
        group.MapPost("/{id:guid}/reviews/{nodeId}", async (Guid id, string nodeId, DecideReviewRequest? request, ExecutionService service, CancellationToken ct) =>
            {
                var result = await service.ReviewAsync(id, nodeId, request, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/executions/{id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("DecideReview")
            .Produces<ExecutionDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // The run's document for a Human review: only for someone who may decide it (checked in the service); never cached, never sniffed.
        group.MapGet("/{id:guid}/reviews/{nodeId}/document", async (Guid id, string nodeId, int? iteration, ReviewDocumentService service, HttpContext http, CancellationToken ct) =>
            {
                var result = await service.OpenAsync(id, nodeId, iteration ?? 0, ct);
                if (!result.IsSuccess)
                {
                    return result.Error!.ToProblem();
                }

                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.File(result.Value!.Bytes, result.Value.ContentType, result.Value.FileName);
            })
            .WithName("GetReviewDocument")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf", additionalContentTypes: ["text/plain", "text/csv", "application/xml", "application/json", "image/png", "image/jpeg", "image/tiff"])
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    /// <summary>The answer to a submission that waited (ADR 0086): the document, how the run ended without one, or 202 when it goes on.</summary>
    private static async Task<IResult> WaitedAsync(RunState run, SubmissionDto submission, string location, ReturnedDocumentService returned, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers[ExecutionIdHeader] = submission.ExecutionId.ToString();
        switch (run.Status)
        {
            case ExecutionStatus.Succeeded when run.ReturnDocumentId is not null:
                var document = await returned.OpenAsync(submission.ExecutionId, direct: true, ct);
                if (!document.IsSuccess)
                {
                    return document.Error!.ToProblem();
                }

                http.Response.Headers[ResultHeader] = "document"; // a returned JSON document would otherwise look like a Submission
                return DocumentFile(document.Value!, http);
            case ExecutionStatus.Succeeded:
                return Results.Ok(submission);
            case ExecutionStatus.Rejected or ExecutionStatus.Failed:
                return Results.Problem(
                    detail: run.FailureMessage,
                    statusCode: run.Status == ExecutionStatus.Rejected ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status500InternalServerError,
                    extensions: new Dictionary<string, object?> { ["code"] = run.FailureCode, ["executionId"] = submission.ExecutionId });
            default:
                return Results.Accepted(location, submission);
        }
    }

    private static IResult DocumentFile(DocumentContent document, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(document.Bytes, document.ContentType, document.FileName);
    }
}
