using Verso.Application.Executions;
using Verso.Application.SharePoint;

namespace Verso.Api.Tests;

/// <summary>Stands in for SharePoint behind a Get SharePoint file step in tests that have none: there is no file. SharePointFileStepTests uses the real service.</summary>
internal sealed class FakeSharePointFetch : ISharePointFileFetch
{
    public Task<FileFetchResult> RunAsync(SharePointFileRequest request, CancellationToken ct) => Task.FromResult(new FileFetchResult(null));
}

/// <summary>Stands in for a SharePoint list behind a Lookup / enrich step in tests that have none: nothing matches. SharePointListTests uses the real service.</summary>
internal sealed class FakeSharePointLookup : ISharePointLookup
{
    public Task<SharePointLookupResult> FindAsync(SharePointLookupRequest request, CancellationToken ct) => Task.FromResult(new SharePointLookupResult(0, null));
}
