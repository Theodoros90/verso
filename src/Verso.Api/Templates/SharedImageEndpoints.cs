using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Templates;

namespace Verso.Api.Templates;

/// <summary>Shared images API, <c>/api/v1/shared-images</c>. Contract documented in docs/api.md, design in ADR 0050.</summary>
public static class SharedImageEndpoints
{
    public static IEndpointRouteBuilder MapSharedImageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/shared-images").WithTags("Shared images").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (SharedImageService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
            .WithName("ListSharedImages")
            .Produces<IReadOnlyList<SharedImageSummaryDto>>();

        group.MapGet("/{key}", async (string key, SharedImageService service, CancellationToken ct, Guid? revision = null) =>
                (await service.GetAsync(key, revision, ct)).ToResult())
            .WithName("GetSharedImage")
            .Produces<SharedImageDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", async (CreateSharedImageRequest request, SharedImageService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/shared-images/{result.Value!.Key}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateSharedImage")
            .RequireAuthorization(Policies.Administration)
            .Produces<SharedImageDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{key}", async (string key, UpdateSharedImageRequest request, SharedImageService service, CancellationToken ct) =>
                (await service.UpdateAsync(key, request, ct)).ToResult())
            .WithName("UpdateSharedImage")
            .RequireAuthorization(Policies.Administration)
            .Produces<SharedImageDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/republish", async (string key, SharedImageService service, CancellationToken ct) =>
                (await service.RepublishAsync(key, ct)).ToResult())
            .WithName("RepublishSharedImageTemplates")
            .RequireAuthorization(Policies.Administration)
            .Produces<SharedImageRepublishDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
