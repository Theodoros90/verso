using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Search;
using MimeKit;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>Runs a MailKit call and turns any failure into Verso's code (never the server's text).</summary>
internal static class MailKitCalls
{
    internal static async Task<T> Run<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (MailboxException)
        {
            throw;
        }
        catch (FolderNotFoundException)
        {
            throw new MailboxException("mailbox.folder_not_found");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new MailboxException(MailKitRules.CodeFor(ex));
        }
    }

    internal static Task Run(Func<Task> call, CancellationToken ct) => Run(async () => { await call(); return true; }, ct);
}

/// <summary>
/// IMAP (MailKit): the folder is opened read-write; unprocessed means "not \Seen". Messages are read with BODY.PEEK (reading never marks them read).
/// The id is <c>UIDVALIDITY:UID</c>, so a folder that was recreated never matches an old id. Processing adds \Seen, and for "move" moves the message
/// to the processed folder (created at the top level when missing). Nothing is sent or deleted.
/// </summary>
internal sealed class ImapSession(ImapClient client, IMailFolder folder) : IMailboxSession
{
    internal static async Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folderName, CancellationToken ct)
    {
        var client = new ImapClient { Timeout = (int)settings.Timeout.TotalMilliseconds, CheckCertificateRevocation = true };
        try
        {
            return await MailKitCalls.Run<IMailboxSession>(async () =>
            {
                await client.ConnectAsync(settings.Server, MailboxProviders.EffectivePort(MailboxProviders.Imap, settings.Security, settings.Port), MailKitRules.Socket(settings.Security), ct);
                await client.AuthenticateAsync(settings.UserName, settings.Secret, ct);
                var folder = string.Equals(folderName, "Inbox", StringComparison.OrdinalIgnoreCase) ? client.Inbox : await client.GetFolderAsync(folderName, ct);
                await folder.OpenAsync(FolderAccess.ReadWrite, ct);
                return new ImapSession(client, folder);
            }, ct);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct) => MailKitCalls.Run<IReadOnlyList<MailSummary>>(async () =>
    {
        var uids = (await folder.SearchAsync(SearchQuery.NotSeen, ct)).OrderBy(u => u.Id).Take(max).ToList();
        if (uids.Count == 0)
        {
            return [];
        }

        var summaries = await folder.FetchAsync(uids, MessageSummaryItems.Envelope | MessageSummaryItems.UniqueId, ct);
        return [.. summaries.OrderBy(s => s.UniqueId.Id).Select(s => new MailSummary(
            $"{folder.UidValidity}:{s.UniqueId.Id}", s.Envelope?.From.Mailboxes.FirstOrDefault()?.Address ?? "", s.Envelope?.Subject ?? ""))];
    }, ct);

    public Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct) => MailKitCalls.Run(async () =>
    {
        if (Uid(id) is not { } uid)
        {
            return MailFetch.Rejected("mail.unreadable");
        }

        var sizes = await folder.FetchAsync([uid], MessageSummaryItems.Size | MessageSummaryItems.UniqueId, ct);
        if (sizes.FirstOrDefault()?.Size is { } size && size > maxBytes)
        {
            return MailFetch.Rejected("mail.too_large");
        }

        try
        {
            return MailFetch.Of(MimeConversion.ToContent(await folder.GetMessageAsync(uid, ct)));
        }
        catch (Exception ex) when (ex is FormatException or ParseException)
        {
            return MailFetch.Rejected("mail.unreadable");
        }
    }, ct);

    public Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct) => MailKitCalls.Run(async () =>
    {
        if (Uid(id) is not { } uid)
        {
            return;
        }

        await folder.AddFlagsAsync(uid, MessageFlags.Seen, true, ct);
        if (after == MailAfter.Move)
        {
            IMailFolder target;
            try
            {
                target = await client.GetFolderAsync(processedFolder, ct);
            }
            catch (FolderNotFoundException)
            {
                var root = client.GetFolder(client.PersonalNamespaces[0]);
                target = await root.CreateAsync(processedFolder, true, ct) ?? throw new MailboxException("mailbox.folder_not_found");
            }

            await folder.MoveToAsync(uid, target, ct);
        }
    }, ct);

    /// <summary>The UID of an id of this folder, or null when the folder's UIDVALIDITY changed since it was listed.</summary>
    private UniqueId? Uid(string id)
    {
        var parts = id.Split(':');
        return parts.Length == 2 && uint.TryParse(parts[0], out var validity) && validity == folder.UidValidity && uint.TryParse(parts[1], out var uid)
            ? new UniqueId(validity, uid)
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(true, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // closing is best effort
        }

        client.Dispose();
    }
}

/// <summary>
/// POP3 (MailKit): one inbox, no folders and no read flag. The id is the server's UIDL. Messages stay on the server unless the step says delete;
/// a run key stops a second run, and only the newest <see cref="Window"/> messages are listed so old, processed ones do not crowd out new mail.
/// Deletions are committed when the session closes (QUIT).
/// </summary>
internal sealed class Pop3Session(Pop3Client client) : IMailboxSession
{
    internal const int Window = 50;

    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);

    internal static async Task<IMailboxSession> OpenAsync(MailboxSettings settings, CancellationToken ct)
    {
        var client = new Pop3Client { Timeout = (int)settings.Timeout.TotalMilliseconds, CheckCertificateRevocation = true };
        try
        {
            return await MailKitCalls.Run<IMailboxSession>(async () =>
            {
                await client.ConnectAsync(settings.Server, MailboxProviders.EffectivePort(MailboxProviders.Pop3, settings.Security, settings.Port), MailKitRules.Socket(settings.Security), ct);
                await client.AuthenticateAsync(settings.UserName, settings.Secret, ct);
                if (!client.Capabilities.HasFlag(Pop3Capabilities.UIDL))
                {
                    throw new MailboxException("mailbox.protocol_error"); // without UIDL a message can't be recognised again
                }

                return new Pop3Session(client);
            }, ct);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct) => MailKitCalls.Run<IReadOnlyList<MailSummary>>(async () =>
    {
        var uids = await client.GetMessageUidsAsync(ct);
        var take = Math.Min(max, Window);
        var first = Math.Max(0, uids.Count - take);
        var result = new List<MailSummary>();
        _index.Clear();
        for (var i = first; i < uids.Count; i++)
        {
            _index[uids[i]] = i;
            var headers = await client.GetMessageHeadersAsync(i, ct);
            result.Add(new MailSummary(uids[i], MimeConversion.AddressOf(headers[HeaderId.From]), headers[HeaderId.Subject] ?? ""));
        }

        return result;
    }, ct);

    public Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct) => MailKitCalls.Run(async () =>
    {
        if (!_index.TryGetValue(id, out var index))
        {
            return MailFetch.Rejected("mail.unreadable");
        }

        if (await client.GetMessageSizeAsync(index, ct) > maxBytes)
        {
            return MailFetch.Rejected("mail.too_large");
        }

        try
        {
            return MailFetch.Of(MimeConversion.ToContent(await client.GetMessageAsync(index, ct)));
        }
        catch (Exception ex) when (ex is FormatException or ParseException)
        {
            return MailFetch.Rejected("mail.unreadable");
        }
    }, ct);

    public Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct) => MailKitCalls.Run(async () =>
    {
        if (after == MailAfter.Delete && _index.TryGetValue(id, out var index))
        {
            await client.DeleteMessageAsync(index, ct);
        }
    }, ct);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(true, CancellationToken.None); // QUIT commits deletions
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // closing is best effort
        }

        client.Dispose();
    }
}
