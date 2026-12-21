using Verso.Application.Configuration;
using Microsoft.AspNetCore.Mvc;
using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Templates;
using Verso.Application.Workflows;

namespace Verso.Api.Workflows;

/// <summary>Workflow API, <c>/api/v1/workflows</c> and <c>/api/v1/node-types</c>. Contract documented in docs/api.md.</summary>
public static class WorkflowEndpoints
{
    /// <summary>Request body cap for a test run: a definition (at most 500,000 characters) and data (at most 1,000,000).</summary>
    public const long MaxTestRunBodyBytes = 1_700_000;

    public static IEndpointRouteBuilder MapWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/node-types", () => Results.Ok(WorkflowService.NodeTypes()))
            .WithTags("Workflows")
            .WithName("ListNodeTypes")
            .RequireAuthorization(Policies.Read)
            .Produces<IReadOnlyList<NodeTypeDto>>();

        var group = app.MapGroup("/api/v1/workflows").WithTags("Workflows").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (WorkflowService service, CancellationToken ct, int page = 1, int pageSize = 25, bool inactive = false) =>
                Results.Ok(await service.ListAsync(page, pageSize, inactive, ct)))
            .WithName("ListWorkflows")
            .Produces<PageResult<WorkflowSummaryDto>>();

        group.MapPost("/", async (CreateWorkflowRequest request, WorkflowService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/workflows/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateWorkflow")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/duplicate", async (Guid id, DuplicateWorkflowRequest request, WorkflowService service, CancellationToken ct) =>
            {
                var result = await service.DuplicateAsync(id, request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/workflows/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("DuplicateWorkflow")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, WorkflowService service, CancellationToken ct) =>
                (await service.GetAsync(id, ct)).ToResult())
            .WithName("GetWorkflow")
            .Produces<WorkflowDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/versions", async (Guid id, WorkflowService service, CancellationToken ct) =>
                (await service.ListVersionsAsync(id, ct)).ToResult())
            .WithName("ListWorkflowVersions")
            .Produces<IReadOnlyList<WorkflowVersionSummaryDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/versions/{versionId:guid}", async (Guid id, Guid versionId, WorkflowService service, HttpContext http, CancellationToken ct) =>
                (await service.GetVersionAsync(id, versionId, ct)).ToVersionedResult(http))
            .WithName("GetWorkflowVersion")
            .Produces<WorkflowVersionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/draft", async (Guid id, WorkflowService service, HttpContext http, CancellationToken ct) =>
                (await service.GetDraftAsync(id, ct)).ToVersionedResult(http))
            .WithName("GetWorkflowDraft")
            .Produces<WorkflowVersionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/draft", async (Guid id, WorkflowService service, HttpContext http, CancellationToken ct) =>
                (await service.StartDraftAsync(id, ct)).ToVersionedResult(http, v => Results.Created($"/api/v1/workflows/{id}/draft", v)))
            .WithName("StartWorkflowDraft")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowVersionDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}/draft", async (
                    Guid id, SaveWorkflowDraftRequest request, [FromHeader(Name = "If-Match")] string? ifMatch,
                    WorkflowService service, HttpContext http, CancellationToken ct) =>
                (await service.SaveDraftAsync(id, ifMatch, request, ct)).ToVersionedResult(http))
            .WithName("SaveWorkflowDraft")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowVersionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        group.MapPost("/{id:guid}/draft/validate", async (Guid id, ValidateWorkflowRequest? request, WorkflowService service, CancellationToken ct) =>
                (await service.ValidateAsync(id, request, ct)).ToResult())
            .WithName("ValidateWorkflowDraft")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowValidationDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // A designer's test run (ADR 0047): the definition (unsaved edits, else the draft, else the latest published version) runs in the Worker with every
        // step that sends, writes or waits for a person or an event simulated. 409 workflow.invalid with the issues when it couldn't be published either.
        group.MapPost("/{id:guid}/test-runs", async (
                    Guid id, Application.Executions.StartTestRunRequest? request,
                    [FromHeader(Name = CorrelationId.Header)] string? correlationId,
                    WorkflowService workflows, Application.Executions.ExecutionService executions, HttpContext http, CancellationToken ct) =>
            {
                var definition = await workflows.TestDefinitionAsync(id, request?.Definition, ct);
                if (!definition.IsSuccess)
                {
                    return definition.Error!.ToProblem();
                }

                var result = await executions.SubmitTestAsync(definition.Value!, request?.Data, correlationId ?? CorrelationId.Get(http), ct, request?.Start);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/executions/{result.Value!.Execution.ExecutionId}", result.Value.Execution)
                    : result.Error!.ToProblem();
            })
            .WithName("StartWorkflowTestRun")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .RequireRateLimiting(Executions.ExecutionEndpoints.SubmissionRateLimit)
            .WithMetadata(new RequestSizeLimitAttribute(MaxTestRunBodyBytes))
            .Produces<Application.Executions.SubmissionDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/draft/publish", async (
                    Guid id, [FromHeader(Name = "If-Match")] string? ifMatch,
                    WorkflowService service, HttpContext http, CancellationToken ct) =>
                (await service.PublishAsync(id, ifMatch, ct)).ToVersionedResult(http))
            .WithName("PublishWorkflowDraft")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowVersionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        group.MapPost("/{id:guid}/activate", async (Guid id, WorkflowService service, CancellationToken ct) =>
                (await service.SetActiveAsync(id, true, ct)).ToResult())
            .WithName("ActivateWorkflow")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:guid}/format", async (Guid id, SetFormatRequest request, WorkflowService service, CancellationToken ct) =>
                (await service.SetFormatAsync(id, request, ct)).ToResult())
            .WithName("SetWorkflowFormat")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate",async (Guid id, WorkflowService service, CancellationToken ct) =>
                (await service.SetActiveAsync(id, false, ct)).ToResult())
            .WithName("DeactivateWorkflow")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .Produces<WorkflowDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // ADR 0057: only a deactivated workflow that never ran, and only an administrator.
        group.MapDelete("/{id:guid}", async (Guid id, WorkflowService service, CancellationToken ct) =>
                await service.DeleteAsync(id, ct) is { IsSuccess: false } failed ? failed.Error!.ToProblem() : Results.NoContent())
            .WithName("DeleteWorkflow")
            .RequireAuthorization(Policies.Administration)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
