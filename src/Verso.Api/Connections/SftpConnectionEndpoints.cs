using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Sftp;

namespace Verso.Api.Connections;

/// <summary>SFTP connection API, <c>/api/v1/sftp-connections</c> (ADR 0040). Administrators only. The password, key and passphrase are write-only: no response carries them.</summary>
public static class SftpConnectionEndpoints
{
    public static IEndpointRouteBuilder MapSftpConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/sftp-connections").WithTags("SFTP connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (SftpConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListSftpConnections")
            .Produces<IReadOnlyList<SftpConnectionDto>>();

        group.MapPost("/", async (SaveSftpConnectionRequest request, SftpConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/sftp-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateSftpConnection")
            .Produces<SftpConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SaveSftpConnectionRequest request, SftpConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdateSftpConnection")
            .Produces<SftpConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, SftpConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivateSftpConnection")
            .Produces<SftpConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, SftpConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivateSftpConnection")
            .Produces<SftpConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, SftpConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/sftp-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestSftpConnectionTest")
            .Produces<SftpConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, SftpConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetSftpConnectionTest")
            .Produces<SftpConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a connection by name in the Upload to SFTP step: key, name and the uploads switch only, for people who may edit workflows.
        app.MapGet("/api/v1/sftp-connection-options", async (SftpConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("SFTP connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListSftpConnectionOptions")
            .Produces<IReadOnlyList<SftpConnectionOptionDto>>();

        return app;
    }
}
