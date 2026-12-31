using Verso.Application.SharePoint;

namespace Verso.Api.Tests;

/// <summary>Stands in for SharePoint behind a Get SharePoint file step in tests that have none: there is no file. SharePointFileStepTests uses the real service.</summary>
internal sealed class FakeSharePointFetch : ISharePointFileFetch
{
    public Task<SharePointFetchResult> RunAsync(SharePointFileRequest request, CancellationToken ct) => Task.FromResult(new SharePointFetchResult(null));
}
