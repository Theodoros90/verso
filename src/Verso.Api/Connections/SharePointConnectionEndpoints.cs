using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.SharePoint;

namespace Verso.Api.Connections;

/// <summary>SharePoint connection API, <c>/api/v1/sharepoint-connections</c> (ADR 0097). Administrators only. The client secret is write-only: no response carries it.</summary>
public static class SharePointConnectionEndpoints
{
    public static IEndpointRouteBuilder MapSharePointConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/sharepoint-connections").WithTags("SharePoint connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (SharePointConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListSharePointConnections")
            .Produces<IReadOnlyList<SharePointConnectionDto>>();

        group.MapPost("/", async (SaveSharePointConnectionRequest request, SharePointConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/sharepoint-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateSharePointConnection")
            .Produces<SharePointConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveSharePointConnectionRequest request, SharePointConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateSharePointConnection")
            .Produces<SharePointConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, SharePointConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateSharePointConnection")
            .Produces<SharePointConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, SharePointConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateSharePointConnection")
            .Produces<SharePointConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, SharePointConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/sharepoint-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestSharePointConnectionTest")
            .Produces<SharePointConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, SharePointConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetSharePointConnectionTest")
            .Produces<SharePointConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the SharePoint folder input: key, name and the reading switch only, for people who may edit workflows.
        app.MapGet("/api/v1/sharepoint-connection-options", async (SharePointConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("SharePoint connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListSharePointConnectionOptions")
            .Produces<IReadOnlyList<SharePointConnectionOptionDto>>();

        return app;
    }
}
