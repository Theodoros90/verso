using Verso.Application.Configuration;
using Microsoft.AspNetCore.Mvc;
using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Templates;

namespace Verso.Api.Templates;

/// <summary>Template API, <c>/api/v1/templates</c>. Contract documented in docs/api.md.</summary>
public static class TemplateEndpoints
{
    public static IEndpointRouteBuilder MapTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/templates").WithTags("Templates").RequireAuthorization(Policies.Read);

        group.MapGet("/", async (TemplateService service, CancellationToken ct, int page = 1, int pageSize = 25, string? categoryId = null, string? kind = null) =>
                (await service.ListAsync(page, pageSize, categoryId, kind, ct)).ToResult())
            .WithName("ListTemplates")
            .Produces<PageResult<TemplateSummaryDto>>()
            .ProducesValidationProblem();

        group.MapPost("/", async (CreateTemplateRequest request, TemplateService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/templates/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreateTemplate")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<TemplateDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, TemplateService service, CancellationToken ct) =>
                (await service.GetAsync(id, ct)).ToResult())
            .WithName("GetTemplate")
            .Produces<TemplateDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:guid}/category", async (Guid id, SetTemplateCategoryRequest request, TemplateService service, CancellationToken ct) =>
                (await service.SetCategoryAsync(id, request, ct)).ToResult())
            .WithName("SetTemplateCategory")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<TemplateDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // ADR 0058: only a template no workflow names and no run or document used, and only an administrator.
        group.MapDelete("/{id:guid}", async (Guid id, TemplateService service, CancellationToken ct) =>
                await service.DeleteAsync(id, ct) is { IsSuccess: false } failed ? failed.Error!.ToProblem() : Results.NoContent())
            .WithName("DeleteTemplate")
            .RequireAuthorization(Policies.Administration)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}/format", async (Guid id, SetFormatRequest request, TemplateService service, CancellationToken ct) =>
                (await service.SetFormatAsync(id, request, ct)).ToResult())
            .WithName("SetTemplateFormat")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<TemplateDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/versions", async (Guid id, TemplateService service, CancellationToken ct) =>
                (await service.ListVersionsAsync(id, ct)).ToResult())
            .WithName("ListTemplateVersions")
            .Produces<IReadOnlyList<TemplateVersionSummaryDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/versions/{versionId:guid}", async (Guid id, Guid versionId, TemplateService service, HttpContext http, CancellationToken ct) =>
                (await service.GetVersionAsync(id, versionId, ct)).ToVersionedResult(http))
            .WithName("GetTemplateVersion")
            .Produces<TemplateVersionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/draft", async (Guid id, TemplateService service, HttpContext http, CancellationToken ct) =>
                (await service.GetDraftAsync(id, ct)).ToVersionedResult(http))
            .WithName("GetTemplateDraft")
            .Produces<TemplateVersionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/draft", async (Guid id, TemplateService service, HttpContext http, CancellationToken ct) =>
                (await service.StartDraftAsync(id, ct)).ToVersionedResult(http, v => Results.Created($"/api/v1/templates/{id}/draft", v)))
            .WithName("StartTemplateDraft")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<TemplateVersionDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}/draft", async (
                    Guid id, SaveDraftRequest request, [FromHeader(Name = "If-Match")] string? ifMatch,
                    TemplateService service, HttpContext http, CancellationToken ct) =>
                (await service.SaveDraftAsync(id, ifMatch, request, ct)).ToVersionedResult(http))
            .WithName("SaveTemplateDraft")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<TemplateVersionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        group.MapPost("/{id:guid}/draft/publish", async (
                    Guid id, [FromHeader(Name = "If-Match")] string? ifMatch,
                    TemplateService service, HttpContext http, CancellationToken ct) =>
                (await service.PublishAsync(id, ifMatch, ct)).ToVersionedResult(http))
            .WithName("PublishTemplateDraft")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<TemplateVersionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        group.MapPost("/{id:guid}/draft/preview/html", async (Guid id, PreviewRequest? request, TemplatePreview preview, CancellationToken ct) =>
                (await preview.PreviewDraftAsync(id, request, ct)).ToResult())
            .WithName("PreviewTemplateDraftHtml")
            .RequireAuthorization(Policies.TemplateAuthoring)
            .Produces<HtmlPreviewDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
