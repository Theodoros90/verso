using Microsoft.Extensions.DependencyInjection;
using Verso.Application;

namespace Verso.UnitTests.Workflows;

/// <summary>
/// The Worker registers its use cases with <see cref="DependencyInjection.AddVersoWorkerUseCases"/> only (never AddVersoApplication, which is the
/// API's), so a service the Worker resolves must be registered there.
/// </summary>
public sealed class WorkerRegistrationTests
{
    [Theory]
    [InlineData(typeof(Application.Forms.FormRequestRetention))] // resolved by the hourly retention pass (ADR 0071)
    [InlineData(typeof(Application.Forms.FormLinkSettings))] // without it the engine fails every Create form link step: form_link.not_configured
    [InlineData(typeof(Application.Uploads.UploadRetention))]
    [InlineData(typeof(Application.Executions.ExecutionEngine))]
    public void The_worker_registers_what_it_resolves(Type service)
    {
        var services = new ServiceCollection().AddVersoWorkerUseCases();

        Assert.Contains(services, d => d.ServiceType == service);
    }
}
