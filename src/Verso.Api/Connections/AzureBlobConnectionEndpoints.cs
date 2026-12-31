using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.AzureBlob;

namespace Verso.Api.Connections;

/// <summary>Azure Blob connection API, <c>/api/v1/azure-blob-connections</c> (ADR 0098). Administrators only. The client secret is write-only: no response carries it.</summary>
public static class AzureBlobConnectionEndpoints
{
    public static IEndpointRouteBuilder MapAzureBlobConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/azure-blob-connections").WithTags("Azure Blob connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (AzureBlobConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListAzureBlobConnections")
            .Produces<IReadOnlyList<AzureBlobConnectionDto>>();

        group.MapPost("/", async (SaveAzureBlobConnectionRequest request, AzureBlobConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/azure-blob-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateAzureBlobConnection")
            .Produces<AzureBlobConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveAzureBlobConnectionRequest request, AzureBlobConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateAzureBlobConnection")
            .Produces<AzureBlobConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, AzureBlobConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateAzureBlobConnection")
            .Produces<AzureBlobConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, AzureBlobConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateAzureBlobConnection")
            .Produces<AzureBlobConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, AzureBlobConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/azure-blob-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestAzureBlobConnectionTest")
            .Produces<AzureBlobConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, AzureBlobConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetAzureBlobConnectionTest")
            .Produces<AzureBlobConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the Azure Blob input: key, name and the reading switch only, for people who may edit workflows.
        app.MapGet("/api/v1/azure-blob-connection-options", async (AzureBlobConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("Azure Blob connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListAzureBlobConnectionOptions")
            .Produces<IReadOnlyList<AzureBlobConnectionOptionDto>>();

        return app;
    }
}
