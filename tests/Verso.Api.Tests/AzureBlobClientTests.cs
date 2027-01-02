using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Verso.Application.AzureBlob;
using Verso.Infrastructure.AzureBlob;

namespace Verso.Api.Tests;

/// <summary>The Azure Blob client of ADR 0098 against scripted answers. Nothing here proves it works with a real storage account.</summary>
public sealed class AzureBlobClientTests
{
    private const string Account = "https://bankdocuments.blob.core.windows.net/";
    private static readonly AzureBlobSettings Settings = new("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", "bankdocuments", "secret & more", TimeSpan.FromSeconds(5));
    private static readonly AzureBlobFile File = new("in & out/L #7.pdf", 5, "0x8D1", "v1", DateTimeOffset.UnixEpoch);

    private sealed class Script(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Auth, string? IfMatch, string? Version, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;
            Sent.Add((request.Method, request.RequestUri!.AbsoluteUri, Header("Authorization"), Header("If-Match"), Header("x-ms-version"),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return request.RequestUri.Host == "login.microsoftonline.com" && request.Method == HttpMethod.Post && Sent.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "access_token": "the-token" }""") }
                : answer(request);
        }
    }

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("Azure's own words with a name in them") };

    private static HttpResponseMessage Page(string blobs, string next = "") => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes($"""<?xml version="1.0" encoding="utf-8"?><EnumerationResults ContainerName="loans"><Blobs>{blobs}</Blobs><NextMarker>{next}</NextMarker></EnumerationResults>""")]),
    };

    private static string Blob(string name, string more = "", string attributes = "") =>
        $"<Blob><Name{attributes}>{name}</Name><Properties><Last-Modified>Tue, 01 Dec 2026 10:00:00 GMT</Last-Modified><Etag>0x8D1</Etag><Content-Length>4</Content-Length>{more}</Properties></Blob>";

    private static async Task<(T Result, Script Script)> RunAsync<T>(Func<HttpRequestMessage, HttpResponseMessage> answer, Func<IAzureBlobSession, Task<T>> call)
    {
        var script = new Script(answer);
        using var client = new AzureBlobClient(script);
        await using var session = await client.OpenAsync(Settings, CancellationToken.None);
        return (await call(session), script);
    }

    private static async Task<AzureBlobException> FailsAsync(Func<HttpRequestMessage, HttpResponseMessage> answer, Func<IAzureBlobSession, Task> call) =>
        await Assert.ThrowsAsync<AzureBlobException>(() => RunAsync(answer, async s => { await call(s); return 0; }));

    private static Task<IReadOnlyList<AzureBlobFile>> List(IAzureBlobSession s) => s.ListAsync("loans", "", false, 100, CancellationToken.None);

    [Fact]
    public async Task It_signs_in_for_storage_and_then_only_sends_GET_requests_to_the_account()
    {
        var (_, script) = await RunAsync(_ => Page(""), async s => { await s.ProbeContainerAsync("loans", CancellationToken.None); return await List(s); });

        Assert.Equal((HttpMethod.Post, "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/v2.0/token"), (script.Sent[0].Method, script.Sent[0].Url));
        Assert.Contains("scope=https%3A%2F%2Fstorage.azure.com%2F.default", script.Sent[0].Body, StringComparison.Ordinal);
        Assert.Contains("client_secret=secret+%26+more", script.Sent[0].Body, StringComparison.Ordinal);
        Assert.Equal(Account + "loans?restype=container&comp=list&maxresults=1", script.Sent[1].Url);
        Assert.All(script.Sent.Skip(1), s => Assert.Equal((HttpMethod.Get, "Bearer the-token", "2023-11-03"), (s.Method, s.Auth, s.Version)));
    }

    [Fact]
    public async Task A_listing_follows_every_page_also_short_and_empty_ones_and_leaves_folders_out()
    {
        var pages = new Queue<HttpResponseMessage>(
        [
            Page(Blob("in/a.pdf", "<Content-MD5>q83v</Content-MD5><BlobType>BlockBlob</BlobType><AccessTier>Hot</AccessTier>") + "<BlobPrefix><Name>in/sub/</Name></BlobPrefix>", "2!m&amp;k"),
            Page("", "3"),
            Page(Blob("in/sub", "<ResourceType>directory</ResourceType>") + Blob("in/") + Blob("in/log.txt", "<BlobType>AppendBlob</BlobType>") + Blob("in/old.pdf", "<AccessTier>Archive</AccessTier>") + Blob("in/odd%EF%BF%BE.pdf", attributes: " Encoded=\"true\"")),
        ]);
        var (files, script) = await RunAsync(_ => pages.Dequeue(), s => s.ListAsync("loans", "in", false, 100, CancellationToken.None));

        Assert.Equal(["a.pdf", "log.txt", "old.pdf", "odd\uFFFE.pdf"], files.Select(f => f.FileName));
        Assert.Equal(("in", 4L, "0x8D1", "md5:q83v|4"), (files[0].Folder, files[0].Size, files[0].ETag, files[0].Version));
        Assert.Equal("etag:0x8D1", files[1].Version); // no MD5
        Assert.Equal([true, false, true, true], files.Select(f => f.IsBlockBlob));
        Assert.Equal([false, false, true, false], files.Select(f => f.Archived));
        Assert.EndsWith("&prefix=in%2F&delimiter=%2F", script.Sent[1].Url, StringComparison.Ordinal);
        Assert.EndsWith("&marker=2%21m%26k", script.Sent[2].Url, StringComparison.Ordinal);
        Assert.EndsWith("&marker=3", script.Sent[3].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sub_folders_are_read_only_when_asked_and_a_folder_with_too_much_fails()
    {
        var (_, script) = await RunAsync(_ => Page(""), s => s.ListAsync("loans", "in", true, 100, CancellationToken.None));
        Assert.DoesNotContain("delimiter", script.Sent[1].Url, StringComparison.Ordinal);
        Assert.Equal("azureblob.folder_too_large", (await FailsAsync(_ => Page(Blob("a") + Blob("b")), s => s.ListAsync("loans", "", false, 1, CancellationToken.None))).Code);
    }

    [Fact]
    public async Task A_file_is_found_by_its_whole_name_capitals_included()
    {
        static Task<AzureBlobFile?> Find(IAzureBlobSession s) => s.FindAsync("loans", "in/a&b.pdf", CancellationToken.None);

        var pages = new Queue<HttpResponseMessage>([Page("", "2"), Page(Blob("in/a&amp;b.pdf", "<AccessTier>Archive</AccessTier>") + Blob("in/a&amp;b.pdf.bak"), "3")]);
        var (found, script) = await RunAsync(_ => pages.Dequeue(), Find); // an empty page isn't the end
        Assert.Equal(("in/a&b.pdf", true), (found!.Name, found.Archived));
        Assert.Equal(3, script.Sent.Count); // the page after the answer isn't asked for
        Assert.EndsWith("&prefix=in%2Fa%26b.pdf", script.Sent[1].Url, StringComparison.Ordinal);

        Assert.Null((await RunAsync(_ => Page(""), Find)).Result);
        Assert.Null((await RunAsync(_ => Page(Blob("in/a&amp;b.pdf.bak")), Find)).Result); // only starts with the name
        Assert.Null((await RunAsync(_ => Page(Blob("in/a&amp;b.pdf", "<ResourceType>directory</ResourceType>")), Find)).Result);
        Assert.Equal("azureblob.container_not_found", (await FailsAsync(_ => Status(HttpStatusCode.NotFound), Find)).Code); // a mistake in the settings, not a missing file
    }

    [Fact]
    public async Task A_download_asks_for_the_listed_version_and_checks_the_checksum()
    {
        static HttpResponseMessage Download(byte[] md5)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("hello"u8.ToArray()) };
            response.Content.Headers.ContentMD5 = md5;
            return response;
        }

#pragma warning disable CA5351 // the checksum Azure sends
        var right = MD5.HashData("hello"u8);
#pragma warning restore CA5351
        var (bytes, script) = await RunAsync(_ => Download(right), s => s.ReadAsync("loans", File, 5, CancellationToken.None));
        Assert.Equal("hello", Encoding.UTF8.GetString(bytes!));
        Assert.Equal((Account + "loans/in%20%26%20out/L%20%237.pdf", "\"0x8D1\""), (script.Sent[1].Url, script.Sent[1].IfMatch));

        Assert.Null((await RunAsync(_ => Download(right), s => s.ReadAsync("loans", File, 4, CancellationToken.None))).Result); // over the limit
        Assert.Equal("azureblob.content_mismatch", (await FailsAsync(_ => Download(new byte[16]), s => s.ReadAsync("loans", File, 5, CancellationToken.None))).Code);
    }

    [Theory]
    [InlineData("../secret/a.pdf")]
    [InlineData("in/../../secret/a.pdf")]
    [InlineData("in/./a.pdf")]
    [InlineData("in//a.pdf")]
    public async Task A_name_that_would_lead_to_another_file_or_container_is_never_asked_for(string name)
    {
        var asked = false;
        var failure = await FailsAsync(_ => { asked = true; return Page(""); }, s => s.ReadAsync("loans", File with { Name = name }, 5, CancellationToken.None));
        Assert.Equal(("azureblob.file_not_found", false), (failure.Code, asked));
    }

    [Theory]
    [InlineData(HttpStatusCode.Found, "azureblob.redirect_refused")]
    [InlineData(HttpStatusCode.Forbidden, "azureblob.access_denied")]
    [InlineData(HttpStatusCode.NotFound, "azureblob.file_not_found")]
    [InlineData(HttpStatusCode.PreconditionFailed, "azureblob.file_changed")]
    [InlineData(HttpStatusCode.BadRequest, "azureblob.file_unreadable")]
    [InlineData(HttpStatusCode.Conflict, "azureblob.file_unreadable")]
    [InlineData(HttpStatusCode.InternalServerError, "azureblob.unavailable")]
    public async Task A_failed_download_gives_Versos_code_and_never_Azures_words(HttpStatusCode status, string code)
    {
        var failure = await FailsAsync(_ => Status(status), s => s.ReadAsync("loans", File, 5, CancellationToken.None));
        Assert.Equal((code, code), (failure.Code, failure.Message));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task A_refused_listing_is_never_put_down_to_one_file(HttpStatusCode status) =>
        Assert.Equal("azureblob.unavailable", (await FailsAsync(_ => Status(status), List)).Code);

    [Fact]
    public async Task An_archived_file_a_missing_container_and_a_request_to_wait_have_their_own_codes()
    {
        var archived = await FailsAsync(_ => { var r = Status(HttpStatusCode.Conflict); r.Headers.Add("x-ms-error-code", "BlobArchived"); return r; }, s => s.ReadAsync("loans", File, 5, CancellationToken.None));
        Assert.Equal("azureblob.archived", archived.Code);
        Assert.Equal("azureblob.container_not_found", (await FailsAsync(_ => Status(HttpStatusCode.NotFound), List)).Code);
        var wait = await FailsAsync(_ => { var r = Status(HttpStatusCode.ServiceUnavailable); r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7)); return r; }, List);
        Assert.Equal(("azureblob.throttled", TimeSpan.FromMinutes(7)), (wait.Code, wait.RetryAfter));
        Assert.Equal(TimeSpan.FromMinutes(1), (await FailsAsync(_ => Status(HttpStatusCode.TooManyRequests), List)).RetryAfter);
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("<Other/>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/secret.txt\">]><EnumerationResults>&e;</EnumerationResults>")]
    [InlineData("<EnumerationResults><Blobs><Blob><Name>a</Name></Blob></Blobs></EnumerationResults>")]
    public async Task An_answer_that_is_not_a_listing_is_refused(string answer) =>
        Assert.Equal("azureblob.protocol_error", (await FailsAsync(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) }, List)).Code);

    [Fact]
    public async Task An_account_name_that_is_not_a_name_never_becomes_an_address()
    {
        var script = new Script(_ => Page(""));
        using var client = new AzureBlobClient(script);
        await Assert.ThrowsAsync<AzureBlobException>(() => client.OpenAsync(Settings with { Account = "evil.example/x" }, CancellationToken.None));
        Assert.Empty(script.Sent);
    }
}
