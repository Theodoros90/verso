using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Verso.Application.Ingestion;

namespace Verso.Archives;

public static class ArchivesRegistration
{
    /// <summary>The 7z and RAR reader of the inputs that unpack archives (ADR 0072 addendum 1), used by the API (File upload) and the Worker.</summary>
    public static IServiceCollection AddVersoArchives(this IServiceCollection services)
    {
        services.TryAddSingleton<IArchiveReader, SharpCompressArchiveReader>();
        return services;
    }
}
