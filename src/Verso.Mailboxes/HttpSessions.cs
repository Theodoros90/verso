using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>Shared HTTP calls of the Graph and Gmail sessions: a bearer request whose failure becomes Verso's code, and a bounded read of a body.</summary>
internal abstract class HttpMailboxSession(HttpClient http, string token) : IMailboxSession
{
    protected HttpClient Http { get; } = http;

    protected async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new MailboxException(MailboxHttp.CodeForException(ex, ct));
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new MailboxException(MailboxHttp.CodeForStatus(status));
        }

        return response;
    }

    protected async Task<JsonDocument> JsonAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var response = await SendAsync(method, url, body, ct);
        return await MailboxHttp.ReadJsonAsync(response, ct) ?? throw new MailboxException("mailbox.protocol_error");
    }

    /// <summary>Reads at most <paramref name="max"/> bytes; null when the body is longer.</summary>
    protected static async Task<MemoryStream?> ReadBoundedAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max)
            {
                await buffer.DisposeAsync();
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        return buffer;
    }

    public abstract Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct);

    public abstract Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct);

    public abstract Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct);

    public ValueTask DisposeAsync()
    {
        Http.Dispose();
        return ValueTask.CompletedTask;
    }

    protected static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>
/// Microsoft 365 through Graph (ADR 0024). Unprocessed means unread. "Inbox" is the well-known folder; another name is looked up among the top-level
/// folders. Reading uses <c>$value</c> (the raw MIME, which does not mark the message read). Processing marks it read and, for "move", moves it to the
/// processed folder (created at the top level when missing).
/// </summary>
internal sealed class GraphSession(HttpClient http, string token, string user, string folderId) : HttpMailboxSession(http, token)
{
    private string Base => $"{GraphMailboxReader.GraphHost}/v1.0/users/{Uri.EscapeDataString(user)}";

    internal static async Task<IMailboxSession> OpenAsync(HttpClient http, string token, string user, string folderName, CancellationToken ct)
    {
        var probe = new GraphSession(http, token, user, "");
        var id = string.Equals(folderName, "Inbox", StringComparison.OrdinalIgnoreCase) ? "inbox"
            : await probe.FindFolderAsync(folderName, ct) ?? throw new MailboxException("mailbox.folder_not_found");
        return new GraphSession(http, token, user, id);
    }

    private async Task<string?> FindFolderAsync(string name, CancellationToken ct)
    {
        var filter = Uri.EscapeDataString($"displayName eq '{name.Replace("'", "''", StringComparison.Ordinal)}'");
        using var doc = await JsonAsync(HttpMethod.Get, $"{Base}/mailFolders?$filter={filter}&$select=id", null, ct);
        return doc.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
            ? Str(value[0], "id")
            : null;
    }

    public override async Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct)
    {
        // Graph requires an $orderby property to appear in $filter too.
        var filter = Uri.EscapeDataString("receivedDateTime ge 1900-01-01T00:00:00Z and isRead eq false");
        using var doc = await JsonAsync(HttpMethod.Get,
            $"{Base}/mailFolders/{Uri.EscapeDataString(folderId)}/messages?$filter={filter}&$orderby=receivedDateTime%20asc&$top={Math.Clamp(max, 1, 1000)}&$select=id,from,subject", null, ct);
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw new MailboxException("mailbox.protocol_error");
        }

        return [.. value.EnumerateArray().Select(m => new MailSummary(
            Str(m, "id"),
            m.TryGetProperty("from", out var from) && from.TryGetProperty("emailAddress", out var address) ? Str(address, "address") : "",
            Str(m, "subject"))).Where(s => s.Id.Length > 0)];
    }

    public override async Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Base}/messages/{Uri.EscapeDataString(id)}/$value", null, ct);
        await using var raw = await ReadBoundedAsync(response, maxBytes, ct);
        return raw is null ? MailFetch.Rejected("mail.too_large") : MimeConversion.Parse(raw);
    }

    public override async Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct)
    {
        using (await SendAsync(HttpMethod.Patch, $"{Base}/messages/{Uri.EscapeDataString(id)}", new { isRead = true }, ct))
        {
        }

        if (after != MailAfter.Move)
        {
            return;
        }

        var target = await FindFolderAsync(processedFolder, ct);
        if (target is null)
        {
            using var created = await JsonAsync(HttpMethod.Post, $"{Base}/mailFolders", new { displayName = processedFolder }, ct);
            target = Str(created.RootElement, "id");
        }

        using (await SendAsync(HttpMethod.Post, $"{Base}/messages/{Uri.EscapeDataString(id)}/move", new { destinationId = target }, ct))
        {
        }
    }
}

/// <summary>
/// Gmail through its REST API (ADR 0024). The folder is a label ("Inbox" is <c>INBOX</c>); unprocessed means it has the <c>UNREAD</c> label. Reading
/// uses <c>format=raw</c> (the raw MIME, which does not mark it read). Processing removes <c>UNREAD</c> and, for "move", adds the processed label
/// (created when missing) and removes the folder's label. Nothing is sent or deleted.
/// </summary>
internal sealed class GmailSession(HttpClient http, string token, string labelId) : HttpMailboxSession(http, token)
{
    private const string Base = $"{GmailMailboxReader.ApiHost}/gmail/v1/users/me";
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);

    internal static async Task<IMailboxSession> OpenAsync(HttpClient http, string token, string folderName, CancellationToken ct)
    {
        var probe = new GmailSession(http, token, "");
        var id = string.Equals(folderName, "Inbox", StringComparison.OrdinalIgnoreCase) ? "INBOX"
            : await probe.FindLabelAsync(folderName, ct) ?? throw new MailboxException("mailbox.folder_not_found");
        return new GmailSession(http, token, id);
    }

    private async Task<string?> FindLabelAsync(string name, CancellationToken ct)
    {
        using var doc = await JsonAsync(HttpMethod.Get, $"{Base}/labels", null, ct);
        return doc.RootElement.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
            ? labels.EnumerateArray().Where(l => string.Equals(Str(l, "name"), name, StringComparison.OrdinalIgnoreCase)).Select(l => Str(l, "id")).FirstOrDefault()
            : null;
    }

    public override async Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct)
    {
        using var list = await JsonAsync(HttpMethod.Get,
            $"{Base}/messages?labelIds={Uri.EscapeDataString(labelId)}&q={Uri.EscapeDataString("is:unread")}&maxResults={Math.Clamp(max, 1, 500)}", null, ct);
        var ids = list.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array
            ? messages.EnumerateArray().Select(m => Str(m, "id")).Where(i => i.Length > 0).Reverse().ToList() // Gmail lists newest first
            : [];
        var result = new List<MailSummary>();
        foreach (var id in ids)
        {
            using var meta = await JsonAsync(HttpMethod.Get, $"{Base}/messages/{Uri.EscapeDataString(id)}?format=metadata&metadataHeaders=From&metadataHeaders=Subject", null, ct);
            string from = "", subject = "";
            if (meta.RootElement.TryGetProperty("payload", out var payload) && payload.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in headers.EnumerateArray())
                {
                    if (string.Equals(Str(h, "name"), "From", StringComparison.OrdinalIgnoreCase))
                    {
                        from = MimeConversion.AddressOf(Str(h, "value"));
                    }
                    else if (string.Equals(Str(h, "name"), "Subject", StringComparison.OrdinalIgnoreCase))
                    {
                        subject = Str(h, "value");
                    }
                }
            }

            if (meta.RootElement.TryGetProperty("sizeEstimate", out var size) && size.TryGetInt64(out var bytes))
            {
                _sizes[id] = bytes;
            }

            result.Add(new MailSummary(id, from, subject));
        }

        return result;
    }

    public override async Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct)
    {
        if (_sizes.TryGetValue(id, out var estimate) && estimate > maxBytes)
        {
            return MailFetch.Rejected("mail.too_large");
        }

        using var response = await SendAsync(HttpMethod.Get, $"{Base}/messages/{Uri.EscapeDataString(id)}?format=raw", null, ct);
        // base64url takes 4 characters per 3 bytes, plus the JSON around it
        await using var body = await ReadBoundedAsync(response, (maxBytes * 4 / 3) + 65536, ct);
        if (body is null)
        {
            return MailFetch.Rejected("mail.too_large");
        }

        string raw;
        try
        {
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            raw = Str(doc.RootElement, "raw");
        }
        catch (JsonException)
        {
            throw new MailboxException("mailbox.protocol_error");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(raw.Replace('-', '+').Replace('_', '/').PadRight((raw.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException)
        {
            return MailFetch.Rejected("mail.unreadable");
        }

        if (bytes.LongLength > maxBytes)
        {
            return MailFetch.Rejected("mail.too_large");
        }

        using var stream = new MemoryStream(bytes);
        return MimeConversion.Parse(stream);
    }

    public override async Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct)
    {
        object change;
        if (after == MailAfter.Move)
        {
            var target = await FindLabelAsync(processedFolder, ct);
            if (target is null)
            {
                using var created = await JsonAsync(HttpMethod.Post, $"{Base}/labels", new { name = processedFolder, labelListVisibility = "labelShow", messageListVisibility = "show" }, ct);
                target = Str(created.RootElement, "id");
            }

            change = new { addLabelIds = new[] { target }, removeLabelIds = new[] { "UNREAD", labelId } };
        }
        else
        {
            change = new { removeLabelIds = new[] { "UNREAD" } };
        }

        using (await SendAsync(HttpMethod.Post, $"{Base}/messages/{Uri.EscapeDataString(id)}/modify", change, ct))
        {
        }
    }
}
