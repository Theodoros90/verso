using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Configuration;

namespace Verso.Api.Configuration;

/// <summary>Format settings API, <c>/api/v1/format-settings</c>. Contract documented in docs/api.md, design in ADR 0049.</summary>
public static class FormatSettingsEndpoints
{
    public static IEndpointRouteBuilder MapFormatSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/format-settings").WithTags("Format settings").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (FormatSettingsService service, CancellationToken ct) => Results.Ok(await service.GetAsync(ct)))
            .WithName("GetFormatSettings")
            .Produces<FormatSettingsDto>();

        group.MapPut("/", async (UpdateFormatSettingsRequest request, FormatSettingsService service, CancellationToken ct) =>
                (await service.UpdateAsync(request, ct)).ToResult())
            .WithName("UpdateFormatSettings")
            .RequireAuthorization(Policies.Administration)
            .Produces<FormatSettingsDto>()
            .ProducesValidationProblem();

        // Several named sets, one of them the default (ADR 0053). GET / PUT /api/v1/format-settings above read and change the default one.
        var sets = app.MapGroup("/api/v1/format-sets").WithTags("Format settings").RequireAuthorization(Policies.Read);

        sets.MapGet("/", async (FormatSettingsService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
            .WithName("ListFormatSets")
            .Produces<IReadOnlyList<FormatSetDto>>();

        sets.MapPost("/", async (SaveFormatSetRequest request, FormatSettingsService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess ? Results.Created($"/api/v1/format-sets/{result.Value!.Key}", result.Value) : result.Error!.ToProblem();
            })
            .WithName("CreateFormatSet")
            .RequireAuthorization(Policies.Administration)
            .Produces<FormatSetDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        sets.MapPut("/{key}", async (string key, SaveFormatSetRequest request, FormatSettingsService service, CancellationToken ct) =>
                (await service.UpdateSetAsync(key, request, ct)).ToResult())
            .WithName("UpdateFormatSet")
            .RequireAuthorization(Policies.Administration)
            .Produces<FormatSetDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        sets.MapPost("/{key}/default", async (string key, FormatSettingsService service, CancellationToken ct) =>
                (await service.SetDefaultAsync(key, ct)).ToResult())
            .WithName("SetDefaultFormatSet")
            .RequireAuthorization(Policies.Administration)
            .Produces<FormatSetDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        sets.MapPost("/{key}/deactivate", async (string key, FormatSettingsService service, CancellationToken ct) =>
                (await service.SetActiveAsync(key, active: false, ct)).ToResult())
            .WithName("DeactivateFormatSet")
            .RequireAuthorization(Policies.Administration)
            .Produces<FormatSetDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        sets.MapPost("/{key}/activate", async (string key, FormatSettingsService service, CancellationToken ct) =>
                (await service.SetActiveAsync(key, active: true, ct)).ToResult())
            .WithName("ActivateFormatSet")
            .RequireAuthorization(Policies.Administration)
            .Produces<FormatSetDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}
