using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Workflows;

namespace Verso.Api.Workflows;

/// <summary>Shared database commands API, <c>/api/v1/database-commands</c>. Contract documented in docs/api.md, design in ADR 0052.</summary>
public static class DatabaseCommandEndpoints
{
    public static IEndpointRouteBuilder MapDatabaseCommandEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/database-commands").WithTags("Database commands").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (DatabaseCommandService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
            .WithName("ListDatabaseCommands")
            .Produces<IReadOnlyList<DatabaseCommandDto>>();

        group.MapPost("/", async (SaveDatabaseCommandRequest request, DatabaseCommandService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/database-commands/{result.Value!.Key}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateDatabaseCommand")
            .RequireAuthorization(Policies.Administration)
            .Produces<DatabaseCommandDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{key}", async (string key, SaveDatabaseCommandRequest request, DatabaseCommandService service, CancellationToken ct) =>
                (await service.UpdateAsync(key, request, ct)).ToResult())
            .WithName("UpdateDatabaseCommand")
            .RequireAuthorization(Policies.Administration)
            .Produces<DatabaseCommandDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/deactivate", async (string key, DatabaseCommandService service, CancellationToken ct) =>
                (await service.SetActiveAsync(key, active: false, ct)).ToResult())
            .WithName("DeactivateDatabaseCommand")
            .RequireAuthorization(Policies.Administration)
            .Produces<DatabaseCommandDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/activate", async (string key, DatabaseCommandService service, CancellationToken ct) =>
                (await service.SetActiveAsync(key, active: true, ct)).ToResult())
            .WithName("ActivateDatabaseCommand")
            .RequireAuthorization(Policies.Administration)
            .Produces<DatabaseCommandDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/republish", async (string key, DatabaseCommandService service, CancellationToken ct) =>
                (await service.RepublishAsync(key, ct)).ToResult())
            .WithName("RepublishDatabaseCommandWorkflows")
            .RequireAuthorization(Policies.Administration)
            .Produces<DatabaseCommandRepublishDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
