using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Ingestion;
using Verso.Application.Workflows;

namespace Verso.Api.Workflows;

/// <summary>Excel templates API, <c>/api/v1/excel-templates</c>. Contract documented in docs/api.md, design in ADR 0078.</summary>
public static class ExcelTemplateEndpoints
{
    public static IEndpointRouteBuilder MapExcelTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/excel-templates").WithTags("Excel templates").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (ExcelTemplateService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
            .WithName("ListExcelTemplates")
            .Produces<IReadOnlyList<ExcelTemplateDto>>();

        group.MapPost("/", async (CreateExcelTemplateRequest request, ExcelTemplateService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/excel-templates/{result.Value!.Key}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateExcelTemplate")
            .RequireAuthorization(Policies.Administration)
            .Produces<ExcelTemplateDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{key}", async (string key, UpdateExcelTemplateRequest request, ExcelTemplateService service, CancellationToken ct) =>
                (await service.UpdateAsync(key, request, ct)).ToResult())
            .WithName("UpdateExcelTemplate")
            .RequireAuthorization(Policies.Administration)
            .Produces<ExcelTemplateDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{key}/file", async (string key, ExcelTemplateService service, CancellationToken ct) =>
            {
                var result = await service.GetFileAsync(key, ct);
                return result.IsSuccess ? Results.File(result.Value!.Content, ExcelWorkbook.ContentType, result.Value.FileName) : result.Error!.ToProblem();
            })
            .WithName("DownloadExcelTemplate")
            .RequireAuthorization(Policies.Administration)
            .Produces(StatusCodes.Status200OK, contentType: ExcelWorkbook.ContentType)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{key}/deactivate", async (string key, ExcelTemplateService service, CancellationToken ct) =>
                (await service.SetActiveAsync(key, active: false, ct)).ToResult())
            .WithName("DeactivateExcelTemplate")
            .RequireAuthorization(Policies.Administration)
            .Produces<ExcelTemplateDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/activate", async (string key, ExcelTemplateService service, CancellationToken ct) =>
                (await service.SetActiveAsync(key, active: true, ct)).ToResult())
            .WithName("ActivateExcelTemplate")
            .RequireAuthorization(Policies.Administration)
            .Produces<ExcelTemplateDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/republish", async (string key, ExcelTemplateService service, CancellationToken ct) =>
                (await service.RepublishAsync(key, ct)).ToResult())
            .WithName("RepublishExcelTemplateWorkflows")
            .RequireAuthorization(Policies.Administration)
            .Produces<ExcelTemplateRepublishDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
