using Verso.Application.AzureBlob;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>Stands in for Azure behind a Get Azure Blob file step in tests that have none: there is no file. AzureBlobFileStepTests uses the real service.</summary>
internal sealed class FakeAzureBlobFetch : IAzureBlobFileFetch
{
    public Task<FileFetchResult> RunAsync(AzureBlobFileRequest request, CancellationToken ct) => Task.FromResult(new FileFetchResult(null));
}
