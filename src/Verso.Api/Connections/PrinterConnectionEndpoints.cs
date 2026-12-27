using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Application.Printing;

namespace Verso.Api.Connections;

/// <summary>Printer connection API, <c>/api/v1/printer-connections</c> (ADR 0084). Administrators only. The password is write-only: no response carries it.</summary>
public static class PrinterConnectionEndpoints
{
    public static IEndpointRouteBuilder MapPrinterConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/printer-connections").WithTags("Printer connections").RequireAuthorization(Policies.Administration);

        group.MapGet("/", async (PrinterConnectionService service, CancellationToken ct, bool includeInactive = false) =>
                Results.Ok(await service.ListAsync(includeInactive, ct)))
            .WithName("ListPrinterConnections")
            .Produces<IReadOnlyList<PrinterConnectionDto>>();

        group.MapPost("/", async (SavePrinterConnectionRequest request, PrinterConnectionService service, CancellationToken ct) =>
            {
                var result = await service.CreateAsync(request, ct);
                return result.IsSuccess
                    ? Results.Created($"/api/v1/printer-connections/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("CreatePrinterConnection")
            .Produces<PrinterConnectionDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}", async (Guid id, SavePrinterConnectionRequest request, PrinterConnectionService service, CancellationToken ct) =>
                (await service.UpdateAsync(id, request, ct)).ToResult())
            .WithName("UpdatePrinterConnection")
            .Produces<PrinterConnectionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/deactivate", async (Guid id, PrinterConnectionService service, CancellationToken ct) =>
                (await service.DeactivateAsync(id, ct)).ToResult())
            .WithName("DeactivatePrinterConnection")
            .Produces<PrinterConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/activate", async (Guid id, PrinterConnectionService service, CancellationToken ct) =>
                (await service.ActivateAsync(id, ct)).ToResult())
            .WithName("ActivatePrinterConnection")
            .Produces<PrinterConnectionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/tests", async (Guid id, PrinterConnectionTests service, CancellationToken ct) =>
            {
                var result = await service.RequestAsync(id, ct);
                return result.IsSuccess
                    ? Results.Accepted($"/api/v1/printer-connections/tests/{result.Value!.Id}", result.Value)
                    : result.Error!.ToProblem();
            })
            .WithName("RequestPrinterConnectionTest")
            .Produces<PrinterConnectionTestDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/tests/{testId:guid}", async (Guid testId, PrinterConnectionTests service, CancellationToken ct) =>
                (await service.GetAsync(testId, ct)).ToResult())
            .WithName("GetPrinterConnectionTest")
            .Produces<PrinterConnectionTestDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Workflow authors pick a printer by name in the Print document step: key, name, the printing switch and what it offers, for people who may edit workflows.
        app.MapGet("/api/v1/printer-connection-options", async (PrinterConnectionService service, CancellationToken ct) => Results.Ok(await service.ListOptionsAsync(ct)))
            .WithTags("Printer connections")
            .RequireAuthorization(Policies.WorkflowAuthoring)
            .WithName("ListPrinterConnectionOptions")
            .Produces<IReadOnlyList<PrinterConnectionOptionDto>>();

        return app;
    }
}
