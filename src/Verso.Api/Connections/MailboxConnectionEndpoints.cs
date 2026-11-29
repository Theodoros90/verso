using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Mailboxes;

namespace Verso.Api.Connections;

/// <summary>Mailbox connection API, <c>/api/v1/mailbox-connections</c> (ADR 0024). Administrators only. The secret is write-only: no response carries it.</summary>
public static class MailboxConnectionEndpoints
{
    public static IEndpointRouteBuilder MapMailboxConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/mailbox-connections").WithTags("Mailbox connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (MailboxConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListMailboxConnections")
            .Produces<IReadOnlyList<MailboxConnectionDto>>();

        group.MapPost("/", async (SaveMailboxConnectionRequest request, MailboxConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/mailbox-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateMailboxConnection")
            .Produces<MailboxConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveMailboxConnectionRequest request, MailboxConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateMailboxConnection")
            .Produces<MailboxConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, MailboxConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateMailboxConnection")
            .Produces<MailboxConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, MailboxConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateMailboxConnection")
            .Produces<MailboxConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, MailboxConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/mailbox-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestMailboxConnectionTest")
            .Produces<MailboxConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, MailboxConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetMailboxConnectionTest")
            .Produces<MailboxConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the Email inbox step: key, name and mailbox type only, for people who may edit workflows.
        app.MapGet("/api/v1/mailbox-connection-options", async (MailboxConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("Mailbox connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListMailboxConnectionOptions")
            .Produces<IReadOnlyList<MailboxConnectionOptionDto>>();

        return app;
    }
}
