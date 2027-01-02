using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Verso.Application.S3;
using Verso.Infrastructure.Connections;

namespace Verso.Infrastructure.S3;

/// <summary>
/// Amazon S3 through its REST API (ADR 0099, point 2; Worker only). One host per bucket, <c>bucket.s3.region.amazonaws.com</c>, built here from checked names.
/// Every request is a signed GET, and no redirect is followed. Failures carry Verso's codes only.
/// </summary>
internal sealed class S3Client : IS3Client, IDisposable
{
    private const int MaxErrorBytes = 64 * 1024;
    private const int MaxListingBytes = 8 * 1024 * 1024;
    private const int PageSize = 1000;
    private const int MaxPages = 500;

    /// <summary>The pause when AWS says to wait but not how long.</summary>
    private static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(1);

    /// <summary>A file may take longer than a listing: at least this much per download.</summary>
    private static readonly TimeSpan MinDownloadTime = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;

    /// <param name="handler">Tests only; otherwise the guarded handler of every outbound call (ADR 0017).</param>
    public S3Client(HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        _http = new HttpClient(handler ?? ApiHttp.CreateHandler(TimeSpan.FromSeconds(30))) { Timeout = Timeout.InfiniteTimeSpan }; // each call has its own limit
        _time = time ?? TimeProvider.System;
    }

    public void Dispose() => _http.Dispose();

    public async Task ProbeBucketAsync(S3Settings settings, string bucket, CancellationToken ct) => await PageAsync(settings, bucket, "", false, 1, "", ct);

    public async Task<IReadOnlyList<S3File>> ListAsync(S3Settings settings, string bucket, string folder, bool subfolders, int maxEntries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var files = new List<S3File>();
        var (entries, token) = (0, "");
        for (var page = 0; page < MaxPages; page++)
        {
            var answer = await PageAsync(settings, bucket, folder.Length == 0 ? "" : folder + "/", !subfolders, PageSize, token, ct);
            foreach (var entry in answer.Elements())
            {
                if (entry.Name.LocalName == "Contents")
                {
                    entries++;
                    if (ToFile(entry) is { } file)
                    {
                        files.Add(file);
                    }
                }
                else if (entry.Name.LocalName == "CommonPrefixes")
                {
                    entries++;
                }
            }

            if (entries > maxEntries)
            {
                throw new S3Exception("s3.folder_too_large");
            }

            // A page can hold fewer entries than asked for: only IsTruncated tells whether more follow.
            if (Text(answer, "IsTruncated") != "true")
            {
                return files;
            }

            token = NextToken(answer);
        }

        throw new S3Exception("s3.folder_too_large");
    }

    public async Task<S3File?> FindAsync(S3Settings settings, string bucket, string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var token = "";
        for (var page = 0; page < MaxPages; page++)
        {
            // Names that start with this one come in order, the name itself first: the first entry decides.
            var answer = await PageAsync(settings, bucket, name, false, 1, token, ct);
            if (answer.Elements().FirstOrDefault(e => e.Name.LocalName == "Contents") is { } entry)
            {
                return ToFile(entry) is { } file && file.Name == name ? file : null;
            }

            if (Text(answer, "IsTruncated") != "true")
            {
                return null;
            }

            token = NextToken(answer); // an empty page isn't the end
        }

        throw new S3Exception("s3.protocol_error");
    }

    public async Task<byte[]?> ReadAsync(S3Settings settings, string bucket, S3File file, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(file);
        if (!S3Rules.IsAddressable(file.Name))
        {
            throw new S3Exception("s3.file_not_found"); // the address would name another file
        }

        var url = new Uri($"{Address(settings, bucket)}/{string.Join('/', file.Name.Split('/').Select(Uri.EscapeDataString))}");
        return await WithLimitAsync(settings.Timeout > MinDownloadTime ? settings.Timeout : MinDownloadTime, async limited =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("If-Match", file.ETag); // exactly the version that was listed
            request.Headers.Add("x-amz-checksum-mode", "ENABLED");
            using var response = await SendAsync(settings, request, limited);
            await ThrowIfFailedAsync(response, oneFile: true, limited);
            var bytes = await ReadBytesAsync(response, maxBytes, limited);
            if (bytes is not null && (bytes.Length != file.Size || !MatchesChecksum(response, bytes)))
            {
                throw new S3Exception("s3.content_mismatch");
            }

            return bytes;
        }, ct);
    }

    private static string Address(S3Settings settings, string bucket)
    {
        // Both become the host, so they are checked here too.
        if (!S3Rules.IsValidBucket(bucket))
        {
            throw new S3Exception("s3.bucket_not_found");
        }

        return S3Rules.IsValidRegion(settings.Region) ? $"https://{bucket}.s3.{settings.Region}.amazonaws.com" : throw new S3Exception("s3.wrong_region");
    }

    private Task<XElement> PageAsync(S3Settings settings, string bucket, string prefix, bool oneLevel, int size, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var query = new List<string> { "list-type=2", $"max-keys={size}" };
        if (prefix.Length > 0)
        {
            query.Add("prefix=" + Uri.EscapeDataString(prefix));
        }

        if (oneLevel)
        {
            query.Add("delimiter=%2F");
        }

        if (token.Length > 0)
        {
            query.Add("continuation-token=" + Uri.EscapeDataString(token));
        }

        query.Sort(StringComparer.Ordinal); // the signature needs them in order, so they are sent in order
        var url = new Uri($"{Address(settings, bucket)}/?{string.Join('&', query)}");
        return WithLimitAsync(settings.Timeout, async limited =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("x-amz-optional-object-attributes", "RestoreStatus"); // otherwise a restored file looks archived
            using var response = await SendAsync(settings, request, limited);
            await ThrowIfFailedAsync(response, oneFile: false, limited);
            return ReadXml(await ReadBytesAsync(response, MaxListingBytes, limited), "ListBucketResult") ?? throw new S3Exception("s3.protocol_error");
        }, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(S3Settings settings, HttpRequestMessage request, CancellationToken ct)
    {
        AwsSignature.SignS3Get(request, settings.AccessKeyId, settings.SecretAccessKey, settings.Region, _time.GetUtcNow());
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>Where the next page starts. Without it, going on would read the first page again.</summary>
    private static string NextToken(XElement answer) =>
        Text(answer, "NextContinuationToken") is { Length: > 0 } token ? token : throw new S3Exception("s3.protocol_error");

    /// <summary>One listed file; null for the marker of a folder.</summary>
    private static S3File? ToFile(XElement entry)
    {
        var name = Text(entry, "Key");
        if (name.EndsWith('/'))
        {
            return null;
        }

        var etag = Text(entry, "ETag");
        if (name.Length == 0 || etag.Length == 0
            || !long.TryParse(Text(entry, "Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || !DateTimeOffset.TryParse(Text(entry, "LastModified"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var modified))
        {
            throw new S3Exception("s3.protocol_error");
        }

        // Archived files that were restored have a date until which the copy can be read. Archive tiers of Intelligent-Tiering don't show here: the download tells.
        var restore = entry.Elements().FirstOrDefault(e => e.Name.LocalName == "RestoreStatus");
        var restored = restore is not null && Text(restore, "RestoreExpiryDate").Length > 0 && Text(restore, "IsRestoreInProgress") != "true";
        return new S3File(name, size, etag, $"etag:{etag}|{size}", modified, Text(entry, "StorageClass") is "GLACIER" or "DEEP_ARCHIVE" && !restored);
    }

    private static string Text(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";

    /// <summary>The answer's root element when it has this name, otherwise null.</summary>
    private static XElement? ReadXml(byte[]? answer, string root)
    {
        try
        {
            using var stream = new MemoryStream(answer ?? []);
            // CheckCharacters off: a file's name may hold control characters, which S3 writes as references XML 1.0 doesn't allow. One such name must not stop a folder.
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CheckCharacters = false });
            return XDocument.Load(reader).Root is { } element && element.Name.LocalName == root ? element : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>False only when S3 sent a checksum of the whole file that Verso can check, and it differs. Checksums of the parts of a file are not checked.</summary>
    private static bool MatchesChecksum(HttpResponseMessage response, byte[] bytes)
    {
        string Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.First() : "";
        if (string.Equals(Header("x-amz-checksum-type"), "COMPOSITE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var crc = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(crc, Crc64Nvme.Compute(bytes));
        return Same(Header("x-amz-checksum-crc64nvme"), crc) && Same(Header("x-amz-checksum-sha256"), SHA256.HashData(bytes));

        // "-3" at the end marks the checksum of three parts, whatever the type header says.
        static bool Same(string sent, byte[] computed) => sent.Length == 0 || sent.Contains('-', StringComparison.Ordinal) || sent == Convert.ToBase64String(computed);
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, bool oneFile, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        // Only S3's code is used. Its message can name the bucket, the file and the access key.
        var error = ReadXml(await ReadBytesAsync(response, MaxErrorBytes, ct), "Error");
        var code = error is null ? "" : Text(error, "Code");
        var status = (int)response.StatusCode;
        if (code == "SlowDown" || status is 429 or 503)
        {
            var after = response.Headers.RetryAfter;
            var pause = after?.Delta ?? (after?.Date is { } date ? date - TimeProvider.System.GetUtcNow() : DefaultPause);
            throw new S3Exception("s3.throttled", pause > TimeSpan.Zero ? pause : DefaultPause);
        }

        throw new S3Exception(code switch
        {
            "InvalidAccessKeyId" or "SignatureDoesNotMatch" => "s3.login_failed",
            "RequestTimeTooSkewed" => "s3.clock_wrong",
            "AuthorizationHeaderMalformed" or "PermanentRedirect" or "TemporaryRedirect" => "s3.wrong_region",
            "InvalidObjectState" => "s3.archived",
            "NoSuchBucket" => "s3.bucket_not_found",
            _ when code.StartsWith("KMS.", StringComparison.Ordinal) => "s3.access_denied", // the file's encryption key refused, or is switched off
            _ => status switch
            {
                >= 300 and < 400 => "s3.wrong_region",
                401 or 403 => "s3.access_denied",
                404 or 410 => oneFile ? "s3.file_not_found" : "s3.bucket_not_found",
                412 => "s3.file_changed",
                < 500 when oneFile => "s3.file_unreadable", // this file only: it must not stop the ones after it
                _ => "s3.unavailable",
            },
        });
    }

    /// <summary>The body, or null when it is longer than <paramref name="maxBytes"/>; never more than one byte over is read.</summary>
    private static async Task<byte[]?> ReadBytesAsync(HttpResponseMessage response, long maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var copy = new MemoryStream();
        return await ApiHttp.CopyLimitedAsync(stream, copy, checked((int)maxBytes + 1), ct) > maxBytes ? null : copy.ToArray();
    }

    /// <summary>Runs a call within its time limit and turns transport failures into Verso's codes: an exception's own text could hold an address.</summary>
    private static async Task<T> WithLimitAsync<T>(TimeSpan limit, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(limit);
        try
        {
            return await call(limited.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new S3Exception("s3.timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new S3Exception("s3.unreachable");
        }
    }
}
