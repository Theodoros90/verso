using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Signatures;

namespace Verso.Api.Connections;

/// <summary>E-signature connection API, <c>/api/v1/signature-connections</c> (ADR 0042). Administrators only. The private key is write-only: no response carries it.</summary>
public static class SignatureConnectionEndpoints
{
    public static IEndpointRouteBuilder MapSignatureConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/signature-connections").WithTags("E-signature connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (SignatureConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListSignatureConnections")
            .Produces<IReadOnlyList<SignatureConnectionDto>>();

        group.MapPost("/", async (SaveSignatureConnectionRequest request, SignatureConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/signature-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateSignatureConnection")
            .Produces<SignatureConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveSignatureConnectionRequest request, SignatureConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateSignatureConnection")
            .Produces<SignatureConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, SignatureConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateSignatureConnection")
            .Produces<SignatureConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, SignatureConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateSignatureConnection")
            .Produces<SignatureConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, SignatureConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/signature-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestSignatureConnectionTest")
            .Produces<SignatureConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, SignatureConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetSignatureConnectionTest")
            .Produces<SignatureConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the Request e-signature step: key, name and the sending switch only.
        app.MapGet("/api/v1/signature-connection-options", async (SignatureConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("E-signature connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListSignatureConnectionOptions")
            .Produces<IReadOnlyList<SignatureConnectionOptionDto>>();

        return app;
    }
}
