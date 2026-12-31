using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Verso.Application.SharePoint;
using Verso.Infrastructure.SharePoint;

namespace Verso.Api.Tests;

/// <summary>The Microsoft Graph client of ADR 0097 against scripted answers. Nothing here proves it works with a real SharePoint.</summary>
public sealed class GraphSharePointClientTests
{
    private const string Site = "https://bank.sharepoint.com/sites/Loans";
    private const string Download = "https://bank.sharepoint.com/_layouts/15/download.aspx?tempauth=not-a-real-token";
    private static readonly SharePointSettings Settings = new("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", "secret & more", TimeSpan.FromSeconds(5));
    private static readonly SharePointFile File = new("drive!1", "item 1", "a.pdf", 5, "v1", DateTimeOffset.UnixEpoch, false);

    private sealed class Script(Func<HttpRequestMessage, HttpResponseMessage?> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Url, string? Auth, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (answer(request) is { } given)
            {
                return given;
            }

            var url = request.RequestUri!.AbsoluteUri;
            return url.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal) ? Json("""{ "access_token": "the-token" }""")
                : url.Contains("/drives?", StringComparison.Ordinal) ? Json("""{ "value": [ { "id": "other", "name": "Archive" }, { "id": "drive!1", "name": "Documents" } ] }""")
                : url.Contains("/sites/bank.sharepoint.com", StringComparison.Ordinal) ? Json("""{ "id": "bank.sharepoint.com,a,b", "displayName": "Loans" }""")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };

    private static async Task<string> CodeAsync(Func<HttpRequestMessage, HttpResponseMessage?> answer, Func<ISharePointSession, Task> call)
    {
        using var client = new GraphSharePointClient(new Script(answer));
        return (await Assert.ThrowsAsync<SharePointException>(async () => await call(await client.OpenAsync(Settings, CancellationToken.None)))).Code;
    }

    private static Task ReadAsync(ISharePointSession s) => s.ReadAsync(File, 100, CancellationToken.None);

    private static Task ListAsync(ISharePointSession s) => s.ListFolderAsync(Site, "documents", "In & out/2026", 3, CancellationToken.None);

    [Fact]
    public async Task The_folder_is_read_page_by_page_with_the_token_and_only_files_are_returned()
    {
        var script = new Script(r => !r.RequestUri!.AbsoluteUri.Contains("/children", StringComparison.Ordinal) ? null
            : r.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                ? Json("""{ "value": [ { "id": "3", "name": "c.pdf", "size": 7, "file": {}, "eTag": "e3", "malware": { "description": "x" }, "lastModifiedDateTime": "2026-12-01T10:00:00Z" } ] }""")
                : Json("""
                    { "@odata.nextLink": "https://graph.microsoft.com/v1.0/drives/x/children?page=2",
                      "value": [ { "id": "1", "name": "sub", "folder": {}, "lastModifiedDateTime": "2026-12-01T10:00:00Z" },
                                 { "id": "2", "name": "b.pdf", "size": 9, "file": {}, "cTag": "c2", "eTag": "e2", "lastModifiedDateTime": "2026-12-01T10:00:00Z" } ] }
                    """));
        using var client = new GraphSharePointClient(script);

        await using var session = await client.OpenAsync(Settings, CancellationToken.None);
        var files = await session.ListFolderAsync(Site, "documents", "In & out/2026", 3, CancellationToken.None);

        Assert.Equal([("b.pdf", "c2", false), ("c.pdf", "e3", true)], files.Select(f => (f.Name, f.Version, f.Malware)));
        Assert.Equal("https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/v2.0/token", script.Sent[0].Url.AbsoluteUri);
        Assert.Contains("client_secret=secret+%26+more", script.Sent[0].Body, StringComparison.Ordinal);
        Assert.All(script.Sent.Skip(1), s => Assert.Equal((HttpMethod.Get, "graph.microsoft.com", "Bearer the-token"), (s.Method, s.Url.Host, s.Auth)));
        Assert.Contains(script.Sent, s => s.Url.AbsoluteUri.Contains("/drives/drive%211/root:/In%20%26%20out/2026:/children?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_with_too_many_entries_or_a_next_page_elsewhere_is_never_read_in_part()
    {
        static HttpResponseMessage Page(int count, string next) => Json(
            $$"""{ "value": [ {{string.Join(',', Enumerable.Range(1, count).Select(i => $$"""{ "id": "{{i}}", "name": "{{i}}.pdf", "file": {}, "lastModifiedDateTime": "2026-12-01T10:00:00Z" }"""))}} ], "@odata.nextLink": "{{next}}" }""");
        static bool Children(HttpRequestMessage r) => r.RequestUri!.AbsoluteUri.Contains("/children", StringComparison.Ordinal);

        Assert.Equal("sharepoint.folder_too_large", await CodeAsync(r => Children(r) ? Page(4, "") : null, ListAsync));
        Assert.Equal("sharepoint.protocol_error", await CodeAsync(r => Children(r) ? Page(1, "https://graph.microsoft.com.evil.example/next") : null, ListAsync));
        Assert.Equal("sharepoint.folder_not_found", await CodeAsync(_ => null, ListAsync));
        Assert.Equal("sharepoint.library_not_found", await CodeAsync(_ => null, s => s.ListFolderAsync(Site, "Nope", "", 3, CancellationToken.None)));
    }

    [Fact]
    public async Task One_file_is_found_by_its_path_and_a_folder_or_nothing_is_not_a_file()
    {
        var script = new Script(r => r.RequestUri!.AbsoluteUri.Contains("/root:/", StringComparison.Ordinal)
            ? r.RequestUri.AbsoluteUri.Contains("%23", StringComparison.Ordinal)
                ? Json("""{ "id": "9", "name": "L #7.pdf", "size": 4, "file": {}, "cTag": "c9", "lastModifiedDateTime": "2026-12-01T10:00:00Z" }""")
                : r.RequestUri.AbsoluteUri.Contains("folder", StringComparison.Ordinal) ? Json("""{ "id": "8", "name": "folder", "folder": {}, "lastModifiedDateTime": "2026-12-01T10:00:00Z" }""") : null
            : null);
        using var client = new GraphSharePointClient(script);
        await using var session = await client.OpenAsync(Settings, CancellationToken.None);

        var file = await session.FindFileAsync(Site, "documents", "In & out/L #7.pdf", CancellationToken.None);
        Assert.Equal(("drive!1", "9", 4L), (file!.DriveId, file.Id, file.Size));
        Assert.Contains("/drives/drive%211/root:/In%20%26%20out/L%20%237.pdf?$select=", script.Sent[^1].Url.AbsoluteUri, StringComparison.Ordinal);
        Assert.Null(await session.FindFileAsync(Site, "documents", "folder", CancellationToken.None));
        Assert.Null(await session.FindFileAsync(Site, "documents", "gone.pdf", CancellationToken.None));
        Assert.Equal("sharepoint.library_not_found", await CodeAsync(_ => null, s => s.FindFileAsync(Site, "Nope", "a.pdf", CancellationToken.None)));
        Assert.All(script.Sent.Skip(1), s => Assert.Equal(HttpMethod.Get, s.Method));
    }

    [Fact]
    public async Task A_download_follows_one_redirect_without_the_token()
    {
        var script = new Script(r => r.RequestUri!.AbsoluteUri.EndsWith("/items/item%201/content", StringComparison.Ordinal) ? Redirect(Download)
            : r.RequestUri.Host == "bank.sharepoint.com" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4, 5]) } : null);
        using var client = new GraphSharePointClient(script);
        await using var session = await client.OpenAsync(Settings, CancellationToken.None);

        Assert.Equal([1, 2, 3, 4, 5], await session.ReadAsync(File, 5, CancellationToken.None));
        Assert.Null(script.Sent[^1].Auth);
        Assert.Null(await session.ReadAsync(File, 4, CancellationToken.None)); // larger than allowed
    }

    [Theory]
    [InlineData("https://evil.example/a.pdf")]
    [InlineData("https://sharepoint.com.evil.example/a.pdf")]
    [InlineData("https://evilsharepoint.com/a.pdf")]
    [InlineData("http://bank.sharepoint.com/a.pdf")]
    [InlineData("https://bank.sharepoint.com:8443/a.pdf")]
    [InlineData("https://user@bank.sharepoint.com/a.pdf")]
    [InlineData("/relative/a.pdf")]
    public async Task A_redirect_anywhere_else_is_refused_and_nothing_is_requested_there(string target)
    {
        var script = new Script(r => r.RequestUri!.AbsoluteUri.EndsWith("/content", StringComparison.Ordinal) ? Redirect(target) : null);
        using var client = new GraphSharePointClient(script);
        await using var session = await client.OpenAsync(Settings, CancellationToken.None);

        Assert.Equal("sharepoint.redirect_refused", (await Assert.ThrowsAsync<SharePointException>(() => session.ReadAsync(File, 100, CancellationToken.None))).Code);
        Assert.Equal(2, script.Sent.Count); // the sign-in and the one request to Graph
    }

    [Fact]
    public async Task A_second_redirect_is_refused() =>
        Assert.Equal("sharepoint.redirect_refused",
            await CodeAsync(r => r.RequestUri!.AbsoluteUri.EndsWith("/content", StringComparison.Ordinal) || r.RequestUri.Host == "bank.sharepoint.com" ? Redirect(Download) : null, ReadAsync));

    [Fact]
    public async Task Being_asked_to_wait_carries_the_time_and_other_failures_their_own_code()
    {
        static HttpResponseMessage Wait(HttpStatusCode code, int seconds) => new(code) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) } };
        using var client = new GraphSharePointClient(new Script(r => r.RequestUri!.Host == "graph.microsoft.com" ? Wait(HttpStatusCode.TooManyRequests, 700) : null));
        await using var session = await client.OpenAsync(Settings, CancellationToken.None);
        var throttled = await Assert.ThrowsAsync<SharePointException>(() => ReadAsync(session));
        Assert.Equal(("sharepoint.throttled", TimeSpan.FromSeconds(700)), (throttled.Code, throttled.RetryAfter));

        static Func<HttpRequestMessage, HttpResponseMessage?> Graph(HttpStatusCode code) => r => r.RequestUri!.Host == "graph.microsoft.com" ? new HttpResponseMessage(code) : null;
        Assert.Equal("sharepoint.access_denied", await CodeAsync(Graph(HttpStatusCode.Forbidden), ReadAsync));
        Assert.Equal("sharepoint.file_not_found", await CodeAsync(Graph(HttpStatusCode.NotFound), ReadAsync));
        Assert.Equal("sharepoint.unavailable", await CodeAsync(Graph(HttpStatusCode.BadGateway), ReadAsync));
        Assert.Equal("sharepoint.login_failed", await CodeAsync(r => r.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null, ReadAsync));
        Assert.Equal("sharepoint.unreachable", await CodeAsync(r => r.Method == HttpMethod.Get ? throw new HttpRequestException("host detail") : null, ReadAsync));
    }

    [Fact]
    public async Task A_site_is_described_with_libraries_and_lists_counted_apart()
    {
        using var client = new GraphSharePointClient(new Script(r => r.RequestUri!.AbsoluteUri.Contains("/lists?", StringComparison.Ordinal)
            ? Json("""{ "value": [ { "id": "1", "list": { "template": "documentLibrary" } }, { "id": "2", "list": { "template": "genericList" } } ] }""") : null));
        await using var session = await client.OpenAsync(Settings, CancellationToken.None);
        Assert.Equal(("Loans", 2, 1), await session.DescribeSiteAsync(Site, CancellationToken.None));
    }
}
