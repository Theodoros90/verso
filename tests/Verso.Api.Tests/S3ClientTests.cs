using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Verso.Application.S3;
using Verso.Infrastructure.S3;

namespace Verso.Api.Tests;

/// <summary>The S3 client of ADR 0099 against scripted answers. Nothing here proves it works with a real bucket.</summary>
public sealed class S3ClientTests
{
    private const string Host = "https://loans.s3.eu-central-1.amazonaws.com/";
    private static readonly S3Settings Settings = new("AKIAIOSFODNN7EXAMPLE", "secret-not-real", "eu-central-1", TimeSpan.FromSeconds(5));
    private static readonly S3File File = new("in & out/L #7+é.pdf", 5, "\"abc\"", "v1", DateTimeOffset.UnixEpoch);

    private sealed class Script(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, Dictionary<string, string> Headers)> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase)));
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Page(string entries, string next = "", bool? truncated = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"""<?xml version="1.0" encoding="UTF-8"?><ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Name>loans</Name><IsTruncated>{(truncated ?? next.Length > 0 ? "true" : "false")}</IsTruncated>{entries}{(next.Length > 0 ? $"<NextContinuationToken>{next}</NextContinuationToken>" : "")}</ListBucketResult>"""),
    };

    private static string Entry(string name, string storageClass = "STANDARD", string more = "") =>
        $"<Contents><Key>{name}</Key><LastModified>2026-12-01T10:00:00.000Z</LastModified><ETag>&quot;abc&quot;</ETag><Size>4</Size><StorageClass>{storageClass}</StorageClass>{more}</Contents>";

    private static HttpResponseMessage Refusal(HttpStatusCode status, string code) => new(status)
    {
        Content = new StringContent(code.Length == 0 ? "" : $"<Error><Code>{code}</Code><Message>AWS's own words with a name in them</Message></Error>"),
    };

    private static async Task<(T Result, Script Script)> RunAsync<T>(Func<HttpRequestMessage, HttpResponseMessage> answer, Func<S3Client, Task<T>> call)
    {
        var script = new Script(answer);
        using var client = new S3Client(script);
        return (await call(client), script);
    }

    private static async Task<S3Exception> FailsAsync(Func<HttpRequestMessage, HttpResponseMessage> answer, Func<S3Client, Task> call) =>
        await Assert.ThrowsAsync<S3Exception>(() => RunAsync(answer, async c => { await call(c); return 0; }));

    private static Task<IReadOnlyList<S3File>> List(S3Client c) => c.ListAsync(Settings, "loans", "", false, 100, CancellationToken.None);

    private static Task<byte[]?> Read(S3Client c) => c.ReadAsync(Settings, "loans", File, 5, CancellationToken.None);

    [Fact]
    public async Task Every_request_is_a_signed_GET_to_the_buckets_own_host()
    {
        var (_, script) = await RunAsync(_ => Page(""), async c => { await c.ProbeBucketAsync(Settings, "loans", CancellationToken.None); return await List(c); });

        Assert.Equal([Host + "?list-type=2&max-keys=1", Host + "?delimiter=%2F&list-type=2&max-keys=1000"], script.Sent.Select(s => s.Url));
        Assert.All(script.Sent, s =>
        {
            Assert.Equal(HttpMethod.Get, s.Method);
            Assert.Contains("/eu-central-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date;x-amz-optional-object-attributes, ", s.Headers["Authorization"], StringComparison.Ordinal);
            Assert.DoesNotContain(s.Headers.Values, v => v.Contains("secret-not-real", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task A_listing_follows_every_page_and_leaves_folders_out()
    {
        var pages = new Queue<HttpResponseMessage>(
        [
            Page(Entry("in/a &amp; b.pdf") + "<CommonPrefixes><Prefix>in/sub/</Prefix></CommonPrefixes>", "1/a+b="),
            Page("", "2"), // an empty page isn't the end
            Page(Entry("in/") + Entry("in/old.pdf", "GLACIER") + Entry("in/deep.pdf", "DEEP_ARCHIVE", "<RestoreStatus><IsRestoreInProgress>true</IsRestoreInProgress></RestoreStatus>")
                + Entry("in/back.pdf", "GLACIER", "<RestoreStatus><IsRestoreInProgress>false</IsRestoreInProgress><RestoreExpiryDate>2027-01-05T00:00:00.000Z</RestoreExpiryDate></RestoreStatus>")
                + Entry("in/instant.pdf", "GLACIER_IR") + Entry("in/odd&#x1;.pdf")),
        ]);
        var (files, script) = await RunAsync(_ => pages.Dequeue(), c => c.ListAsync(Settings, "loans", "in", false, 100, CancellationToken.None));

        Assert.Equal(["a & b.pdf", "old.pdf", "deep.pdf", "back.pdf", "instant.pdf", "odd\u0001.pdf"], files.Select(f => f.FileName));
        Assert.Equal(("in", 4L, "\"abc\"", "etag:\"abc\"|4"), (files[0].Folder, files[0].Size, files[0].ETag, files[0].Version));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), files[0].Modified);
        Assert.Equal([false, true, true, false, false, false], files.Select(f => f.Archived));
        Assert.Equal(Host + "?delimiter=%2F&list-type=2&max-keys=1000&prefix=in%2F", script.Sent[0].Url);
        Assert.Equal(Host + "?continuation-token=1%2Fa%2Bb%3D&delimiter=%2F&list-type=2&max-keys=1000&prefix=in%2F", script.Sent[1].Url);
        Assert.Equal(3, script.Sent.Count);
    }

    [Fact]
    public async Task Sub_folders_are_read_only_when_asked_and_a_folder_with_too_much_fails()
    {
        var (_, script) = await RunAsync(_ => Page(""), c => c.ListAsync(Settings, "loans", "in", true, 100, CancellationToken.None));
        Assert.DoesNotContain("delimiter", script.Sent[0].Url, StringComparison.Ordinal);
        Assert.Equal("s3.folder_too_large", (await FailsAsync(_ => Page(Entry("a") + "<CommonPrefixes><Prefix>b/</Prefix></CommonPrefixes>"), c => c.ListAsync(Settings, "loans", "", false, 1, CancellationToken.None))).Code);
        Assert.Equal("s3.protocol_error", (await FailsAsync(_ => Page(Entry("a"), truncated: true), List)).Code); // more to come, but not where
    }

    [Fact]
    public async Task A_file_is_found_by_its_whole_name_capitals_included()
    {
        static Task<S3File?> Find(S3Client c) => c.FindAsync(Settings, "loans", "in/a&b.pdf", CancellationToken.None);

        var pages = new Queue<HttpResponseMessage>([Page("", "2"), Page(Entry("in/a&amp;b.pdf", "GLACIER"), "3")]);
        var (found, script) = await RunAsync(_ => pages.Dequeue(), Find); // an empty page isn't the end
        Assert.Equal(("in/a&b.pdf", true), (found!.Name, found.Archived));
        Assert.Equal([Host + "?list-type=2&max-keys=1&prefix=in%2Fa%26b.pdf", Host + "?continuation-token=2&list-type=2&max-keys=1&prefix=in%2Fa%26b.pdf"], script.Sent.Select(s => s.Url));

        Assert.Null((await RunAsync(_ => Page(""), Find)).Result);
        Assert.Null((await RunAsync(_ => Page(Entry("in/a&amp;b.pdf.bak"), "2"), Find)).Result); // only starts with the name
        Assert.Equal("s3.protocol_error", (await FailsAsync(_ => Page("", truncated: true), Find)).Code);
        Assert.Equal("s3.bucket_not_found", (await FailsAsync(_ => Refusal(HttpStatusCode.NotFound, "NoSuchBucket"), Find)).Code); // a mistake in the settings, not a missing file
        Assert.Equal("s3.access_denied", (await FailsAsync(_ => Refusal(HttpStatusCode.Forbidden, "AccessDenied"), Find)).Code);
    }

    private static HttpResponseMessage Download(params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("hello"u8.ToArray()) };
        foreach (var (name, value) in headers)
        {
            response.Headers.Add(name, value);
        }

        return response;
    }

    [Fact]
    public async Task A_download_asks_for_the_listed_version_and_checks_size_and_checksum()
    {
        var crc = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(crc, Crc64Nvme.Compute("hello"u8));
        var right = ("x-amz-checksum-crc64nvme", Convert.ToBase64String(crc));
        var (bytes, script) = await RunAsync(_ => Download(right, ("x-amz-checksum-type", "FULL_OBJECT")), Read);
        Assert.Equal("hello", Encoding.UTF8.GetString(bytes!));
        Assert.Equal((Host + "in%20%26%20out/L%20%237%2B%C3%A9.pdf", "\"abc\"", "ENABLED"), (script.Sent[0].Url, script.Sent[0].Headers["If-Match"], script.Sent[0].Headers["x-amz-checksum-mode"]));

        const string wrong = "AAAAAAAAAAA=";
        Assert.NotNull((await RunAsync(_ => Download(), Read)).Result); // older files have no checksum
        Assert.NotNull((await RunAsync(_ => Download(("x-amz-checksum-sha256", Convert.ToBase64String(SHA256.HashData("hello"u8)))), Read)).Result);
        Assert.NotNull((await RunAsync(_ => Download(("x-amz-checksum-sha256", wrong), ("x-amz-checksum-type", "COMPOSITE")), Read)).Result); // of the parts, not of the file
        Assert.NotNull((await RunAsync(_ => Download(("x-amz-checksum-sha256", wrong + "-3")), Read)).Result);
        Assert.Equal("s3.content_mismatch", (await FailsAsync(_ => Download(("x-amz-checksum-crc64nvme", wrong)), Read)).Code);
        Assert.Equal("s3.content_mismatch", (await FailsAsync(_ => Download(("x-amz-checksum-sha256", wrong)), Read)).Code);
        Assert.Equal("s3.content_mismatch", (await FailsAsync(_ => Download(right), c => c.ReadAsync(Settings, "loans", File with { Size = 6 }, 9, CancellationToken.None))).Code);
        Assert.Null((await RunAsync(_ => Download(right), c => c.ReadAsync(Settings, "loans", File, 4, CancellationToken.None))).Result); // over the limit
    }

    [Fact]
    public void The_checksum_gives_the_published_check_value() => Assert.Equal(0xAE8B14860A799888UL, Crc64Nvme.Compute("123456789"u8));

    [Theory]
    [InlineData("../secret/a.pdf")]
    [InlineData("in/../../secret/a.pdf")]
    [InlineData("in/./a.pdf")]
    [InlineData("in//a.pdf")]
    public async Task A_name_that_would_lead_to_another_file_is_never_asked_for(string name)
    {
        var asked = false;
        var failure = await FailsAsync(_ => { asked = true; return Page(""); }, c => c.ReadAsync(Settings, "loans", File with { Name = name }, 5, CancellationToken.None));
        Assert.Equal(("s3.file_not_found", false), (failure.Code, asked));
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, "PermanentRedirect", "s3.wrong_region", "s3.wrong_region")]
    [InlineData(HttpStatusCode.BadRequest, "AuthorizationHeaderMalformed", "s3.wrong_region", "s3.wrong_region")]
    [InlineData(HttpStatusCode.Forbidden, "InvalidAccessKeyId", "s3.login_failed", "s3.login_failed")]
    [InlineData(HttpStatusCode.Forbidden, "SignatureDoesNotMatch", "s3.login_failed", "s3.login_failed")]
    [InlineData(HttpStatusCode.Forbidden, "RequestTimeTooSkewed", "s3.clock_wrong", "s3.clock_wrong")]
    [InlineData(HttpStatusCode.Forbidden, "AccessDenied", "s3.access_denied", "s3.access_denied")]
    [InlineData(HttpStatusCode.Forbidden, "", "s3.access_denied", "s3.access_denied")]
    [InlineData(HttpStatusCode.NotFound, "NoSuchBucket", "s3.bucket_not_found", "s3.bucket_not_found")]
    [InlineData(HttpStatusCode.NotFound, "NoSuchKey", "s3.bucket_not_found", "s3.file_not_found")]
    [InlineData(HttpStatusCode.Forbidden, "InvalidObjectState", "s3.archived", "s3.archived")]
    [InlineData(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "s3.file_changed", "s3.file_changed")]
    [InlineData(HttpStatusCode.BadRequest, "KMS.DisabledException", "s3.access_denied", "s3.access_denied")]
    [InlineData(HttpStatusCode.BadRequest, "InvalidRequest", "s3.unavailable", "s3.file_unreadable")]
    [InlineData(HttpStatusCode.InternalServerError, "InternalError", "s3.unavailable", "s3.unavailable")]
    public async Task A_refusal_gives_Versos_code_and_never_AWSs_words(HttpStatusCode status, string code, string listing, string download)
    {
        var failures = (await FailsAsync(_ => Refusal(status, code), List), await FailsAsync(_ => Refusal(status, code), Read));
        Assert.Equal((listing, listing, download, download), (failures.Item1.Code, failures.Item1.Message, failures.Item2.Code, failures.Item2.Message));
    }

    [Fact]
    public async Task A_request_to_wait_says_how_long()
    {
        var wait = await FailsAsync(_ => { var r = Refusal(HttpStatusCode.ServiceUnavailable, "SlowDown"); r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7)); return r; }, List);
        Assert.Equal(("s3.throttled", TimeSpan.FromMinutes(7)), (wait.Code, wait.RetryAfter));
        Assert.Equal(TimeSpan.FromMinutes(1), (await FailsAsync(_ => Refusal(HttpStatusCode.ServiceUnavailable, "SlowDown"), Read)).RetryAfter);
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("<Other/>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/secret.txt\">]><ListBucketResult>&e;</ListBucketResult>")]
    [InlineData("<ListBucketResult><Contents><Key>a</Key></Contents></ListBucketResult>")]
    public async Task An_answer_that_is_not_a_listing_is_refused(string answer) =>
        Assert.Equal("s3.protocol_error", (await FailsAsync(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) }, List)).Code);

    [Fact]
    public async Task A_bucket_or_region_that_is_not_a_name_never_becomes_an_address()
    {
        var script = new Script(_ => Page(""));
        using var client = new S3Client(script);
        await Assert.ThrowsAsync<S3Exception>(() => client.ProbeBucketAsync(Settings, "evil.example/x", CancellationToken.None));
        await Assert.ThrowsAsync<S3Exception>(() => client.ProbeBucketAsync(Settings with { Region = "eu.evil.example/" }, "loans", CancellationToken.None));
        await Assert.ThrowsAsync<S3Exception>(() => client.ReadAsync(Settings, "evil.example/x", File, 5, CancellationToken.None));
        Assert.Empty(script.Sent);
    }

    [Fact]
    public async Task A_lost_connection_has_its_own_code() =>
        Assert.Equal("s3.unreachable", (await FailsAsync(_ => throw new HttpRequestException("loans.s3.eu-central-1.amazonaws.com"), List)).Message);
}
