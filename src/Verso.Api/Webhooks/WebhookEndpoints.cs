using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Templates;
using Verso.Application.Webhooks;

namespace Verso.Api.Webhooks;

/// <summary>Event webhooks API, <c>/api/v1/webhooks</c>, for administrators. Contract documented in docs/api.md, design in ADR 0083.</summary>
public static class WebhookEndpoints
{
    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/webhooks").WithTags("Webhooks").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (WebhookService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
            .WithName("ListWebhooks")
            .Produces<IReadOnlyList<WebhookDto>>();

        group.MapPost("/", async (SaveWebhookRequest request, WebhookService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/webhooks/{result.Value!.Webhook.Key}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateWebhook")
            .Produces<WebhookSecretDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{key}", async (string key, SaveWebhookRequest request, WebhookService service, CancellationToken ct) => (await service.UpdateAsync(key, request, ct)).ToResult())
            .WithName("UpdateWebhook")
            .Produces<WebhookDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{key}/deactivate", async (string key, WebhookService service, CancellationToken ct) => (await service.SetActiveAsync(key, active: false, ct)).ToResult())
            .WithName("DeactivateWebhook")
            .Produces<WebhookDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{key}/activate", async (string key, WebhookService service, CancellationToken ct) => (await service.SetActiveAsync(key, active: true, ct)).ToResult())
            .WithName("ActivateWebhook")
            .Produces<WebhookDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/secret", async (string key, WebhookService service, CancellationToken ct) => (await service.ReplaceSecretAsync(key, ct)).ToResult())
            .WithName("ReplaceWebhookSecret")
            .Produces<WebhookSecretDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/secret/end-previous", async (string key, WebhookService service, CancellationToken ct) => (await service.EndPreviousSecretAsync(key, ct)).ToResult())
            .WithName("EndPreviousWebhookSecret")
            .Produces<WebhookDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{key}/test", async (string key, WebhookService service, CancellationToken ct) => (await service.TestAsync(key, ct)).ToResult())
            .WithName("TestWebhook")
            .Produces<WebhookDeliveryDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{key}/deliveries", async (string key, WebhookService service, CancellationToken ct, int page = 1, int pageSize = 25) =>
                (await service.DeliveriesAsync(key, page, pageSize, ct)).ToResult())
            .WithName("ListWebhookDeliveries")
            .Produces<PageResult<WebhookDeliveryDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{key}/deliveries/{id:guid}/resend", async (string key, Guid id, WebhookService service, CancellationToken ct) => (await service.ResendAsync(key, id, ct)).ToResult())
            .WithName("ResendWebhookDelivery")
            .Produces<WebhookDeliveryDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
