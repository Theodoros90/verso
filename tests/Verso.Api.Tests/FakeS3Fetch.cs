using Verso.Application.S3;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>Stands in for AWS behind a Get S3 file step in tests that have none: there is no file. S3FileStepTests uses the real service.</summary>
internal sealed class FakeS3Fetch : IS3FileFetch
{
    public Task<FileFetchResult> RunAsync(S3FileRequest request, CancellationToken ct) => Task.FromResult(new FileFetchResult(null));
}
