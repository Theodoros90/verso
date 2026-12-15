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

        return app;
    }
}
