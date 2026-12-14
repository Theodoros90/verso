using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Assistant;

namespace Verso.Api.Assistant;

/// <summary>
/// The Assistant, <c>/api/v1/assistant</c> (ADR 0045): any Verso role asks a question about the workspace. The API builds the context the person's roles
/// allow, records the question and queues the Worker, which asks the model on the bank's server. A person reads only their own messages, kept 24 hours.
/// </summary>
public static class AssistantEndpoints
{
    public static IEndpointRouteBuilder MapAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/assistant").WithTags("Assistant").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (AssistantService service, CancellationToken ct) => Results.Ok(await service.GetAsync(ct)))
            .WithName("GetAssistant")
            .Produces<AssistantDto>();

        group.MapPost("/messages", async (AskAssistantRequest request, AssistantService service, CancellationToken ct) =>
            {
                var result = await service.AskAsync(request, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/assistant/messages/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("AskAssistant")
            .Produces<AssistantMessageDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/messages/{id:guid}", async (Guid id, AssistantService service, CancellationToken ct) =>
                (await service.GetMessageAsync(id, ct)).ToResult())
            .WithName("GetAssistantMessage")
            .Produces<AssistantMessageDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}
