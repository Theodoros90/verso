using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.SharePoint;
using Verso.Infrastructure.Connections;

namespace Verso.Infrastructure.SharePoint;

/// <summary>
/// SharePoint Online through Microsoft Graph (ADR 0097, point 2; Worker only). Two hosts, both fixed here: the sign-in and Graph. Besides the sign-in every
/// request is a GET. Redirects are never followed by the handler; a file download follows exactly one, to an https address under <c>.sharepoint.com</c> and
/// without the access token. That address works without a sign-in while it is valid, so it never leaves this class: failures carry Verso's codes only.
/// </summary>
internal sealed class GraphSharePointClient : ISharePointClient, IDisposable
{
    private const string LoginHost = "https://login.microsoftonline.com";
    private const string GraphHost = "graph.microsoft.com";
    private const string Graph = "https://" + GraphHost + "/v1.0";
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const string FileFields = "id,name,size,file,folder,cTag,eTag,lastModifiedDateTime,malware";
    private const int PageSize = 200;
    private const int MaxPages = 200;

    /// <summary>The start of the content type id of every folder in a list.</summary>
    private const string FolderContentType = "0x0120";

    /// <summary>The pause when Microsoft says to wait but not how long.</summary>
    private static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(1);

    /// <summary>A file may take longer than a list: at least this much per download.</summary>
    private static readonly TimeSpan MinDownloadTime = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;

    /// <param name="handler">Tests only; otherwise the guarded handler of every outbound call (ADR 0017).</param>
    public GraphSharePointClient(HttpMessageHandler? handler = null) =>
        _http = new HttpClient(handler ?? ApiHttp.CreateHandler(TimeSpan.FromSeconds(30))) { Timeout = Timeout.InfiniteTimeSpan }; // each call has its own limit

    public void Dispose() => _http.Dispose();

    public async Task<ISharePointSession> OpenAsync(SharePointSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var token = await WithLimitAsync(settings.Timeout, async limited =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{LoginHost}/{Uri.EscapeDataString(settings.TenantId)}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(
                [
                    new("grant_type", "client_credentials"),
                    new("client_id", settings.ClientId),
                    new("client_secret", settings.ClientSecret),
                    new("scope", $"https://{GraphHost}/.default"),
                ]),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limited);
            ThrowIfAskedToWait(response);
            if (!response.IsSuccessStatusCode)
            {
                throw new SharePointException((int)response.StatusCode >= 500 ? "sharepoint.unavailable" : "sharepoint.login_failed");
            }

            using var answer = await ReadJsonAsync(response, limited);
            return Text(answer.RootElement, "access_token") is { Length: > 0 } t ? t : throw new SharePointException("sharepoint.protocol_error");
        }, ct);
        return new Session(this, settings.Timeout, token);
    }

    private sealed class Session(GraphSharePointClient owner, TimeSpan timeout, string token) : ISharePointSession
    {
        /// <summary>The column names of a list, read only when an answer leaves one out.</summary>
        private readonly Dictionary<SharePointListRef, HashSet<string>> _columns = [];

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<(string Name, int Libraries, int Lists)> DescribeSiteAsync(string site, CancellationToken ct)
        {
            var (id, name) = await FindSiteAsync(site, ct);
            var libraries = await PagesAsync($"{Graph}/sites/{Escape(id)}/drives?$select=id,name&$top={PageSize}", "sharepoint.site_not_found", int.MaxValue, ct);
            var lists = await PagesAsync($"{Graph}/sites/{Escape(id)}/lists?$select=id,list&$top={PageSize}", "sharepoint.site_not_found", int.MaxValue, ct);

            // Graph lists document libraries as lists too; they are counted once, as libraries.
            return (name, libraries.Count, lists.Count(l => !(l.TryGetProperty("list", out var info) && Text(info, "template") == "documentLibrary")));
        }

        public async Task<IReadOnlyList<SharePointFile>> ListFolderAsync(string site, string library, string folder, int maxEntries, CancellationToken ct)
        {
            var driveId = await FindLibraryAsync(site, library, ct);
            var at = folder.Length == 0 ? "root" : $"root:/{string.Join('/', folder.Split('/').Select(Escape))}:";
            var entries = await PagesAsync(
                $"{Graph}/drives/{Escape(driveId)}/{at}/children?$select={FileFields}&$top={PageSize}",
                "sharepoint.folder_not_found", maxEntries, ct);
            return [.. entries.Where(e => e.TryGetProperty("file", out _)).Select(e => ToFile(driveId, e))];
        }

        public async Task<SharePointFile?> FindFileAsync(string site, string library, string path, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(path);
            var driveId = await FindLibraryAsync(site, library, ct);
            try
            {
                using var answer = await GetAsync(
                    new Uri($"{Graph}/drives/{Escape(driveId)}/root:/{string.Join('/', path.Split('/').Select(Escape))}?$select={FileFields}"), "sharepoint.file_not_found", ct);
                return answer.RootElement.TryGetProperty("file", out _) ? ToFile(driveId, answer.RootElement) : null;
            }
            catch (SharePointException ex) when (ex.Code == "sharepoint.file_not_found")
            {
                return null;
            }
        }

        public async Task<byte[]?> ReadAsync(SharePointFile file, long maxBytes, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(file);
            return await WithLimitAsync(timeout > MinDownloadTime ? timeout : MinDownloadTime, async limited =>
            {
                using var response = await SendAsync(new Uri($"{Graph}/drives/{Escape(file.DriveId)}/items/{Escape(file.Id)}/content"), limited);
                if ((int)response.StatusCode is < 300 or >= 400)
                {
                    ThrowIfFailed(response, "sharepoint.file_not_found");
                    return await ReadBytesAsync(response, maxBytes, limited);
                }

                var target = response.Headers.Location;
                if (!IsDownloadAddress(target))
                {
                    throw new SharePointException("sharepoint.redirect_refused");
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, target); // no access token
                using var download = await owner._http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limited);
                if ((int)download.StatusCode is >= 300 and < 400)
                {
                    throw new SharePointException("sharepoint.redirect_refused"); // one redirect, not two
                }

                ThrowIfFailed(download, "sharepoint.file_not_found");
                return await ReadBytesAsync(download, maxBytes, limited);
            }, ct);
        }

        public async Task<SharePointListRef> FindListAsync(string site, string list, CancellationToken ct)
        {
            var (siteId, _) = await FindSiteAsync(site, ct);
            var lists = await PagesAsync($"{Graph}/sites/{Escape(siteId)}/lists?$select=id,displayName&$top={PageSize}", "sharepoint.site_not_found", int.MaxValue, ct);
            return lists.Where(l => string.Equals(Text(l, "displayName"), list, StringComparison.OrdinalIgnoreCase)).Select(l => Text(l, "id")).FirstOrDefault(l => l is { Length: > 0 }) is { } id
                ? new SharePointListRef(siteId, id)
                : throw new SharePointException("sharepoint.list_not_found");
        }

        public async Task<IReadOnlyList<SharePointListEntry>> ListItemsAsync(SharePointListRef list, IReadOnlyList<SharePointCondition> conditions, int maxItems, CancellationToken ct)
        {
            // The filter's columns are asked for too, as in Microsoft's example of a filter on fields.
            var filter = conditions.Count == 0 ? ""
                : $"&$expand={Fields(conditions.Select(c => c.Column).Distinct(StringComparer.Ordinal))}&$filter={Escape(SharePointListRules.Filter(conditions))}";
            var items = await PagesAsync($"{Items(list)}?$select=id,createdDateTime,contentType{filter}&$top={PageSize}", "sharepoint.list_not_found", maxItems, ct,
                tooLarge: "sharepoint.list_too_large");
            return [.. items.Where(i => !IsFolder(i)).Select(i =>
                Text(i, "id") is { Length: > 0 } id
                && DateTimeOffset.TryParse(Text(i, "createdDateTime"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var created)
                    ? new SharePointListEntry(id, created)
                    : throw new SharePointException("sharepoint.protocol_error"))];
        }

        public async Task<JsonObject?> ReadItemAsync(SharePointListRef list, string itemId, IReadOnlyList<string> columns, CancellationToken ct)
        {
            try
            {
                using var answer = await GetAsync(new Uri($"{Items(list)}/{Escape(itemId)}?$select=id&$expand={Fields(columns)}"), "sharepoint.item_not_found", ct);
                return await PickAsync(list, answer.RootElement, columns, ct);
            }
            catch (SharePointException ex) when (ex.Code == "sharepoint.item_not_found")
            {
                return null;
            }
        }

        public async Task<IReadOnlyList<JsonObject>> FindItemsAsync(SharePointListRef list, string filter, IReadOnlyList<string> columns, CancellationToken ct)
        {
            var items = await PagesAsync($"{Items(list)}?$select=id,contentType&$expand={Fields(columns)}&$filter={Escape(filter)}&$top={PageSize}",
                "sharepoint.list_not_found", int.MaxValue, ct, enough: i => !IsFolder(i));
            var found = new List<JsonObject>();
            foreach (var item in items.Where(i => !IsFolder(i)).Take(2))
            {
                found.Add(await PickAsync(list, item, columns, ct));
            }

            return found;
        }

        private static string Items(SharePointListRef list) => $"{Graph}/sites/{Escape(list.SiteId)}/lists/{Escape(list.ListId)}/items";

        /// <summary>Column names are letters, digits and _ only, so they need no encoding.</summary>
        private static string Fields(IEnumerable<string> columns) => $"fields($select={string.Join(',', columns)})";

        private static bool IsFolder(JsonElement item) =>
            item.TryGetProperty("contentType", out var type) && Text(type, "id")?.StartsWith(FolderContentType, StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>The values of these columns only. One the answer leaves out is empty, unless the list has no such column.</summary>
        private async Task<JsonObject> PickAsync(SharePointListRef list, JsonElement item, IReadOnlyList<string> columns, CancellationToken ct)
        {
            if (!item.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
            {
                throw new SharePointException("sharepoint.protocol_error");
            }

            var values = new JsonObject();
            foreach (var column in columns)
            {
                if (fields.TryGetProperty(column, out var value))
                {
                    values[column] = value.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(value.GetRawText());
                    continue;
                }

                var names = await ColumnsAsync(list, ct);
                if (!names.Contains(column) && !(column.EndsWith("LookupId", StringComparison.Ordinal) && names.Contains(column[..^"LookupId".Length])))
                {
                    throw new SharePointException("sharepoint.column_not_found");
                }

                values[column] = null;
            }

            return values;
        }

        private async Task<HashSet<string>> ColumnsAsync(SharePointListRef list, CancellationToken ct)
        {
            if (!_columns.TryGetValue(list, out var names))
            {
                var columns = await PagesAsync($"{Graph}/sites/{Escape(list.SiteId)}/lists/{Escape(list.ListId)}/columns?$select=name&$top={PageSize}", "sharepoint.list_not_found", int.MaxValue, ct);
                _columns[list] = names = [.. columns.Select(c => Text(c, "name")).OfType<string>()];
            }

            return names;
        }

        private async Task<string> FindLibraryAsync(string site, string library, CancellationToken ct)
        {
            var (siteId, _) = await FindSiteAsync(site, ct);
            var drives = await PagesAsync($"{Graph}/sites/{Escape(siteId)}/drives?$select=id,name&$top={PageSize}", "sharepoint.site_not_found", int.MaxValue, ct);
            return drives.Where(d => string.Equals(Text(d, "name"), library, StringComparison.OrdinalIgnoreCase)).Select(d => Text(d, "id")).FirstOrDefault(d => d is { Length: > 0 })
                   ?? throw new SharePointException("sharepoint.library_not_found");
        }

        private async Task<(string Id, string Name)> FindSiteAsync(string site, CancellationToken ct)
        {
            var address = new Uri(site);
            var path = address.AbsolutePath.Trim('/');
            using var answer = await GetAsync(
                new Uri($"{Graph}/sites/{address.Host}{(path.Length == 0 ? "" : ":/" + string.Join('/', path.Split('/').Select(Escape)))}?$select=id,displayName"), "sharepoint.site_not_found", ct);
            return Text(answer.RootElement, "id") is { Length: > 0 } id
                ? (id, Text(answer.RootElement, "displayName") ?? "")
                : throw new SharePointException("sharepoint.protocol_error");
        }

        /// <summary>Every entry of a list, following next-page addresses on Graph only; with <paramref name="enough"/>, until two entries meet it.</summary>
        private async Task<List<JsonElement>> PagesAsync(
            string url, string notFound, int maxEntries, CancellationToken ct, string tooLarge = "sharepoint.folder_too_large", Func<JsonElement, bool>? enough = null)
        {
            var entries = new List<JsonElement>();
            var next = new Uri(url);
            for (var page = 0; page < MaxPages; page++)
            {
                using var answer = await GetAsync(next, notFound, ct);
                if (!answer.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
                {
                    throw new SharePointException("sharepoint.protocol_error");
                }

                entries.AddRange(value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()));
                if (entries.Count > maxEntries)
                {
                    throw new SharePointException(tooLarge);
                }

                if (enough is not null && entries.Where(enough).Skip(1).Any())
                {
                    return entries;
                }

                if (Text(answer.RootElement, "@odata.nextLink") is not { Length: > 0 } link)
                {
                    return entries;
                }

                next = Uri.TryCreate(link, UriKind.Absolute, out var uri) && IsHttps(uri) && uri.Host == GraphHost ? uri : throw new SharePointException("sharepoint.protocol_error");
            }

            throw new SharePointException(tooLarge);
        }

        private Task<JsonDocument> GetAsync(Uri url, string notFound, CancellationToken ct) => WithLimitAsync(timeout, async limited =>
        {
            using var response = await SendAsync(url, limited);
            ThrowIfFailed(response, notFound);
            return await ReadJsonAsync(response, limited);
        }, ct);

        private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await owner._http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    private static SharePointFile ToFile(string driveId, JsonElement entry)
    {
        var modified = Text(entry, "lastModifiedDateTime");
        if (Text(entry, "id") is not { Length: > 0 } id || Text(entry, "name") is not { Length: > 0 } name
            || !DateTimeOffset.TryParse(modified, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
        {
            throw new SharePointException("sharepoint.protocol_error");
        }

        var size = entry.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var bytes) ? bytes : 0;
        var version = Text(entry, "cTag") is { Length: > 0 } cTag ? cTag : Text(entry, "eTag") is { Length: > 0 } eTag ? eTag : $"{modified}|{size}";
        return new SharePointFile(driveId, id, name, size, version, at, entry.TryGetProperty("malware", out var malware) && malware.ValueKind != JsonValueKind.Null);
    }

    /// <summary>Where a download may be redirected to: https on the usual port, a host under sharepoint.com, no user in the address.</summary>
    internal static bool IsDownloadAddress(Uri? target) =>
        target is { IsAbsoluteUri: true } && IsHttps(target) && target.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsHttps(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static string Escape(string part) => Uri.EscapeDataString(part);

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void ThrowIfAskedToWait(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
        {
            return;
        }

        var after = response.Headers.RetryAfter;
        var pause = after?.Delta ?? (after?.Date is { } date ? date - TimeProvider.System.GetUtcNow() : DefaultPause);
        throw new SharePointException("sharepoint.throttled", pause > TimeSpan.Zero ? pause : DefaultPause);
    }

    private static void ThrowIfFailed(HttpResponseMessage response, string notFound)
    {
        ThrowIfAskedToWait(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new SharePointException((int)response.StatusCode switch
            {
                401 or 403 => "sharepoint.access_denied",
                404 or 410 => notFound,
                400 when notFound is "sharepoint.list_not_found" or "sharepoint.item_not_found" => "sharepoint.query_refused", // the columns and filter an author chose
                _ => "sharepoint.unavailable",
            });
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(response, MaxJsonBytes, ct) ?? throw new SharePointException("sharepoint.protocol_error");
        try
        {
            var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
            // not JSON: below
        }

        throw new SharePointException("sharepoint.protocol_error");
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
            throw new SharePointException("sharepoint.timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new SharePointException("sharepoint.unreachable");
        }
    }
}
