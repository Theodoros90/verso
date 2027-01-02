using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Verso.Application.AzureBlob;
using Verso.Infrastructure.Connections;

namespace Verso.Infrastructure.AzureBlob;

/// <summary>
/// Azure Blob Storage through its REST API (ADR 0098, point 2; Worker only). Two hosts: the sign-in, and the storage account whose name an administrator gave,
/// both built here. Besides the sign-in every request is a GET, and no redirect is followed. Failures carry Verso's codes only.
/// </summary>
internal sealed class AzureBlobClient : IAzureBlobClient, IDisposable
{
    private const string LoginHost = "https://login.microsoftonline.com";
    private const string Scope = "https://storage.azure.com/.default";
    private const string BlobHost = ".blob.core.windows.net";
    private const string ServiceVersion = "2023-11-03";
    private const int MaxTokenBytes = 64 * 1024;
    private const int MaxListingBytes = 32 * 1024 * 1024;
    private const int PageSize = 5000;
    private const int MaxPages = 500;
    private const int FindSize = 5;

    /// <summary>The pause when Azure says to wait but not how long.</summary>
    private static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(1);

    /// <summary>A file may take longer than a listing: at least this much per download.</summary>
    private static readonly TimeSpan MinDownloadTime = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;

    /// <param name="handler">Tests only; otherwise the guarded handler of every outbound call (ADR 0017).</param>
    public AzureBlobClient(HttpMessageHandler? handler = null) =>
        _http = new HttpClient(handler ?? ApiHttp.CreateHandler(TimeSpan.FromSeconds(30))) { Timeout = Timeout.InfiniteTimeSpan }; // each call has its own limit

    public void Dispose() => _http.Dispose();

    public async Task<IAzureBlobSession> OpenAsync(AzureBlobSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!AzureBlobRules.IsValidAccount(settings.Account))
        {
            throw new AzureBlobException("azureblob.unreachable"); // the name becomes the host, so it is checked here too
        }

        var token = await WithLimitAsync(settings.Timeout, async limited =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{LoginHost}/{Uri.EscapeDataString(settings.TenantId)}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(
                [
                    new("grant_type", "client_credentials"),
                    new("client_id", settings.ClientId),
                    new("client_secret", settings.ClientSecret),
                    new("scope", Scope),
                ]),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limited);
            ThrowIfAskedToWait(response);
            if (!response.IsSuccessStatusCode)
            {
                throw new AzureBlobException((int)response.StatusCode >= 500 ? "azureblob.unavailable" : "azureblob.login_failed");
            }

            return ReadToken(await ReadBytesAsync(response, MaxTokenBytes, limited));
        }, ct);
        return new Session(this, $"https://{settings.Account}{BlobHost}", settings.Timeout, token);
    }

    private sealed class Session(AzureBlobClient owner, string address, TimeSpan timeout, string token) : IAzureBlobSession
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task ProbeContainerAsync(string container, CancellationToken ct) => await PageAsync(container, "", 1, "", ct);

        public async Task<IReadOnlyList<AzureBlobFile>> ListAsync(string container, string folder, bool subfolders, int maxEntries, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(folder);
            var query = (folder.Length == 0 ? "" : "&prefix=" + Uri.EscapeDataString(folder + "/")) + (subfolders ? "" : "&delimiter=%2F");
            var files = new List<AzureBlobFile>();
            var (entries, marker) = (0, "");
            for (var page = 0; page < MaxPages; page++)
            {
                var answer = await PageAsync(container, query, PageSize, marker, ct);
                foreach (var entry in answer.Element("Blobs")?.Elements() ?? [])
                {
                    entries++;
                    if (entry.Name.LocalName == "Blob" && ToFile(entry) is { } file)
                    {
                        files.Add(file);
                    }
                }

                if (entries > maxEntries)
                {
                    throw new AzureBlobException("azureblob.folder_too_large");
                }

                // A page can hold fewer entries than asked for, even none: only an empty marker means the end.
                marker = answer.Element("NextMarker")?.Value ?? "";
                if (marker.Length == 0)
                {
                    return files;
                }
            }

            throw new AzureBlobException("azureblob.folder_too_large");
        }

        public async Task<AzureBlobFile?> FindAsync(string container, string name, CancellationToken ct)
        {
            // Names that start with this one come in order, the name itself first: the first entries decide. A listing also tells the kind, the tier and the
            // checksum before anything is downloaded.
            var query = "&prefix=" + Uri.EscapeDataString(name);
            var marker = "";
            for (var page = 0; page < MaxPages; page++)
            {
                var answer = await PageAsync(container, query, FindSize, marker, ct);
                var entries = answer.Element("Blobs")?.Elements("Blob").ToList() ?? [];
                marker = answer.Element("NextMarker")?.Value ?? "";
                if (entries.Count > 0 || marker.Length == 0)
                {
                    return entries.Select(ToFile).FirstOrDefault(f => f?.Name == name);
                }
            }

            throw new AzureBlobException("azureblob.protocol_error");
        }

        public async Task<byte[]?> ReadAsync(string container, AzureBlobFile file, long maxBytes, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(file);
            if (!AzureBlobRules.IsAddressable(file.Name))
            {
                throw new AzureBlobException("azureblob.file_not_found"); // the address would name another file
            }

            var url = new Uri($"{Container(container)}/{string.Join('/', file.Name.Split('/').Select(Uri.EscapeDataString))}");
            return await WithLimitAsync(timeout > MinDownloadTime ? timeout : MinDownloadTime, async limited =>
            {
                using var response = await SendAsync(url, file.ETag, limited);
                ThrowIfFailed(response, oneFile: true);
                var bytes = await ReadBytesAsync(response, maxBytes, limited);
                if (bytes is not null && response.Content.Headers.ContentMD5 is { Length: > 0 } expected && !Md5(bytes).AsSpan().SequenceEqual(expected))
                {
                    throw new AzureBlobException("azureblob.content_mismatch");
                }

                return bytes;
            }, ct);
        }

        private string Container(string container) =>
            AzureBlobRules.IsValidContainer(container) ? $"{address}/{container}" : throw new AzureBlobException("azureblob.container_not_found");

        private Task<XElement> PageAsync(string container, string query, int size, string marker, CancellationToken ct)
        {
            var url = new Uri($"{Container(container)}?restype=container&comp=list&maxresults={size}{query}{(marker.Length == 0 ? "" : "&marker=" + Uri.EscapeDataString(marker))}");
            return WithLimitAsync(timeout, async limited =>
            {
                using var response = await SendAsync(url, null, limited);
                ThrowIfFailed(response, oneFile: false);
                return ReadListing(await ReadBytesAsync(response, MaxListingBytes, limited));
            }, ct);
        }

        private async Task<HttpResponseMessage> SendAsync(Uri url, string? etag, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("x-ms-version", ServiceVersion);
            if (etag is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", etag.StartsWith('"') ? etag : $"\"{etag}\""); // a listing gives it without quotes
            }

            return await owner._http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    /// <summary>One listed file; null for the entry of a folder (accounts with a hierarchical namespace list them too).</summary>
    private static AzureBlobFile? ToFile(XElement entry)
    {
        var properties = entry.Element("Properties");
        string Property(string name) => properties?.Element(name)?.Value ?? "";
        var name = entry.Element("Name")?.Value ?? "";
        if (entry.Element("Name")?.Attribute("Encoded")?.Value == "true")
        {
            name = Uri.UnescapeDataString(name); // names XML can't carry
        }

        if (name.EndsWith('/') || Property("ResourceType") == "directory")
        {
            return null;
        }

        var etag = Property("Etag");
        if (name.Length == 0 || etag.Length == 0
            || !long.TryParse(Property("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || !DateTimeOffset.TryParse(Property("Last-Modified"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var modified))
        {
            throw new AzureBlobException("azureblob.protocol_error");
        }

        var md5 = Property("Content-MD5");
        return new AzureBlobFile(name, size, etag, md5.Length > 0 ? $"md5:{md5}|{size}" : $"etag:{etag}", modified,
            Property("BlobType") is "" or "BlockBlob", Property("AccessTier") == "Archive");
    }

    private static string ReadToken(byte[]? answer)
    {
        try
        {
            using var document = JsonDocument.Parse(answer ?? []);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("access_token", out var token)
                && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        catch (JsonException)
        {
            // not JSON: below
        }

        throw new AzureBlobException("azureblob.protocol_error");
    }

    private static XElement ReadListing(byte[]? answer)
    {
        try
        {
            using var stream = new MemoryStream(answer ?? []);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            if (XDocument.Load(reader).Root is { } root && root.Name.LocalName == "EnumerationResults")
            {
                return root;
            }
        }
        catch (XmlException)
        {
            // not XML: below
        }

        throw new AzureBlobException("azureblob.protocol_error");
    }

#pragma warning disable CA5351 // The only checksum Azure offers. It finds a damaged download; it is no protection against anyone, and none is claimed.
    private static byte[] Md5(byte[] bytes) => MD5.HashData(bytes);
#pragma warning restore CA5351

    private static void ThrowIfAskedToWait(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
        {
            return;
        }

        var after = response.Headers.RetryAfter;
        var pause = after?.Delta ?? (after?.Date is { } date ? date - TimeProvider.System.GetUtcNow() : DefaultPause);
        throw new AzureBlobException("azureblob.throttled", pause > TimeSpan.Zero ? pause : DefaultPause);
    }

    private static void ThrowIfFailed(HttpResponseMessage response, bool oneFile)
    {
        ThrowIfAskedToWait(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new AzureBlobException((int)response.StatusCode switch
            {
                >= 300 and < 400 => "azureblob.redirect_refused",
                401 or 403 => "azureblob.access_denied",
                404 or 410 => oneFile ? "azureblob.file_not_found" : "azureblob.container_not_found",
                409 when response.Headers.TryGetValues("x-ms-error-code", out var codes) && codes.Contains("BlobArchived") => "azureblob.archived",
                412 => "azureblob.file_changed",
                < 500 when oneFile => "azureblob.file_unreadable", // this file only: it must not stop the ones after it
                _ => "azureblob.unavailable",
            });
        }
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
            throw new AzureBlobException("azureblob.timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new AzureBlobException("azureblob.unreachable");
        }
    }
}
