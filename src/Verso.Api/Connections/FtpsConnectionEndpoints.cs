using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Ftps;

namespace Verso.Api.Connections;

/// <summary>FTPS connection API, <c>/api/v1/ftps-connections</c> (ADR 0064). Administrators only. The password is write-only: no response carries it.</summary>
public static class FtpsConnectionEndpoints
{
    public static IEndpointRouteBuilder MapFtpsConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/ftps-connections").WithTags("FTPS connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (FtpsConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListFtpsConnections")
            .Produces<IReadOnlyList<FtpsConnectionDto>>();

        group.MapPost("/", async (SaveFtpsConnectionRequest request, FtpsConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/ftps-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateFtpsConnection")
            .Produces<FtpsConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveFtpsConnectionRequest request, FtpsConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateFtpsConnection")
            .Produces<FtpsConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, FtpsConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateFtpsConnection")
            .Produces<FtpsConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, FtpsConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateFtpsConnection")
            .Produces<FtpsConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, FtpsConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/ftps-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestFtpsConnectionTest")
            .Produces<FtpsConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, FtpsConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetFtpsConnectionTest")
            .Produces<FtpsConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the FTPS folder input: key, name and the reading switch only, for people who may edit workflows.
        app.MapGet("/api/v1/ftps-connection-options", async (FtpsConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("FTPS connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListFtpsConnectionOptions")
            .Produces<IReadOnlyList<FtpsConnectionOptionDto>>();

        return app;
    }
}
