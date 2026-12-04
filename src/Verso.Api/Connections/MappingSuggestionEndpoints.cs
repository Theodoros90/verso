using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Connections;

namespace Verso.Api.Connections;

/// <summary>
/// Suggest mappings, <c>/api/v1/mapping-suggestions</c> (ADR 0031): a workflow author asks the model on the bank's server which source field fills which
/// template field of a Map fields step. The API only records the request; the Worker calls the model. Field names only, never values.
/// </summary>
public static class MappingSuggestionEndpoints
{
    public static IEndpointRouteBuilder MapMappingSuggestionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/mapping-suggestions").WithTags("Workflows").RequireAuthorization(Policies.WorkflowAuthoring);

        group.MapPost("/", async (RequestMappingSuggestionsRequest request, MappingSuggestionService service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(request, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/mapping-suggestions/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestMappingSuggestions")
            .Produces<MappingSuggestionDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, MappingSuggestionService service, CancellationToken ct) =>
                (await service.GetAsync(id, ct)).ToResult())
            .WithName("GetMappingSuggestions")
            .Produces<MappingSuggestionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}
