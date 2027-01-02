using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.S3;

namespace Verso.Api.Connections;

/// <summary>Amazon S3 connection API, <c>/api/v1/s3-connections</c> (ADR 0099). Administrators only. The secret access key is write-only: no response carries it.</summary>
public static class S3ConnectionEndpoints
{
    public static IEndpointRouteBuilder MapS3ConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/s3-connections").WithTags("Amazon S3 connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (S3ConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListS3Connections")
            .Produces<IReadOnlyList<S3ConnectionDto>>();

        group.MapPost("/", async (SaveS3ConnectionRequest request, S3ConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/s3-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateS3Connection")
            .Produces<S3ConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveS3ConnectionRequest request, S3ConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateS3Connection")
            .Produces<S3ConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, S3ConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateS3Connection")
            .Produces<S3ConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, S3ConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateS3Connection")
            .Produces<S3ConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, S3ConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/s3-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestS3ConnectionTest")
            .Produces<S3ConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, S3ConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetS3ConnectionTest")
            .Produces<S3ConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the Amazon S3 input: key, name and the reading switch only, for people who may edit workflows.
        app.MapGet("/api/v1/s3-connection-options", async (S3ConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("Amazon S3 connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListS3ConnectionOptions")
            .Produces<IReadOnlyList<S3ConnectionOptionDto>>();

        return app;
    }
}
