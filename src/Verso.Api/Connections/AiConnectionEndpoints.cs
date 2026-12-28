using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Connections;

namespace Verso.Api.Connections;

/// <summary>AI connection API, <c>/api/v1/ai-connections</c> (ADR 0087). Administrators only. The secret is write-only: no response carries it.</summary>
public static class AiConnectionEndpoints
{
    public static IEndpointRouteBuilder MapAiConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/ai-connections").WithTags("AI connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (AiConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListAiConnections")
            .Produces<IReadOnlyList<AiConnectionDto>>();

        group.MapPost("/", async (SaveAiConnectionRequest request, AiConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/ai-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateAiConnection")
            .Produces<AiConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveAiConnectionRequest request, AiConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateAiConnection")
            .Produces<AiConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, AiConnectionService service, CancellationToken ct) =>
                (await service.SetActiveAsync(id, false, ct)).ToResult())
            .WithName("DeactivateAiConnection")
            .Produces<AiConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, AiConnectionService service, CancellationToken ct) =>
                (await service.SetActiveAsync(id, true, ct)).ToResult())
            .WithName("ActivateAiConnection")
            .Produces<AiConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, RequestAiConnectionTestRequest request, AiConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, request, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/ai-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestAiConnectionTest")
            .Produces<AiConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, AiConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetAiConnectionTest")
            .Produces<AiConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection and one of its approved models: names and permissions only, never the address or the sign-in.
        app.MapGet("/api/v1/ai-connection-options", async (AiConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("AI connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListAiConnectionOptions")
            .Produces<IReadOnlyList<AiConnectionOptionDto>>();

        return app;
    }
}
