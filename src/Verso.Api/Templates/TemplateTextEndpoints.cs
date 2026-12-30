using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Templates;

namespace Verso.Api.Templates;

/// <summary>
/// Write with AI in the template designer (ADR 0093): a template author describes a text and gets a first version to edit. The API only records the request; the
/// Worker calls the model. Field names and types are sent, never values.
/// </summary>
public static class TemplateTextEndpoints
{
    public static IEndpointRouteBuilder MapTemplateTextEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/template-text-options", async (TemplateTextService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("Templates")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .WithName("ListTemplateTextOptions")
            .Produces<IReadOnlyList<TemplateTextOptionDto>>();

        var group = app.MapGroup("/api/v1/template-text-requests").WithTags("Templates").RequireAuthorization(Policies.TemplateAuthoring);

        group.MapPost("/", async (RequestTemplateTextRequest request, TemplateTextService service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(request, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/template-text-requests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestTemplateText")
            .Produces<TemplateTextDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, TemplateTextService service, CancellationToken ct) => (await service.GetAsync(id, ct)).ToResult())
            .WithName("GetTemplateText")
            .Produces<TemplateTextDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}
