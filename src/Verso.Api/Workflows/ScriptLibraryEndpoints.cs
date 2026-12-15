using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Workflows;

namespace Verso.Api.Workflows;

/// <summary>Shared JavaScript functions API, <c>/api/v1/script-library</c>. Contract documented in docs/api.md, design in ADR 0051.</summary>
public static class ScriptLibraryEndpoints
{
    public static IEndpointRouteBuilder MapScriptLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/script-library").WithTags("Shared JavaScript functions").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (ScriptLibraryService service, CancellationToken ct) => Results.Ok(await service.GetAsync(ct)))
            .WithName("GetScriptLibrary")
            .Produces<ScriptLibraryDto>();

        group.MapPut("/", async (UpdateScriptLibraryRequest request, ScriptLibraryService service, CancellationToken ct) =>
                (await service.UpdateAsync(request, ct)).ToResult())
            .WithName("UpdateScriptLibrary")
            .RequireAuthorization(Policies.Administration)
            .Produces<ScriptLibraryDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/republish", async (ScriptLibraryService service, CancellationToken ct) => (await service.RepublishAsync(ct)).ToResult())
            .WithName("RepublishScriptLibraryWorkflows")
            .RequireAuthorization(Policies.Administration)
            .Produces<ScriptLibraryRepublishDto>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
