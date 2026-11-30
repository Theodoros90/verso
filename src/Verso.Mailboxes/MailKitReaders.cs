using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Security;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>Shared rules of the IMAP and POP3 readers (MailKit, MIT): TLS always (implicit or STARTTLS, never plain text), the certificate is always checked, never the server's own message.</summary>
internal static class MailKitRules
{
    internal static SecureSocketOptions Socket(string security) => security == MailboxProviders.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect;

    internal static string CodeFor(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            switch (e)
            {
                case SslHandshakeException:
                    return "mailbox.certificate_untrusted";
                case MailKit.Security.AuthenticationException:
                    return "mailbox.login_failed";
                case SocketException:
                    return "mailbox.unreachable";
                case TimeoutException:
                case OperationCanceledException:
                    return "mailbox.timeout";
                case ProtocolException:
                    return "mailbox.protocol_error";
            }

            if (e.InnerException is null)
            {
                break;
            }
        }

        return "mailbox.unreachable";
    }
}

/// <summary>IMAP through MailKit. Signs in with the login and the secret (password) and lists the folders only; no message is opened (ADR 0024).</summary>
public sealed class ImapMailboxReader : IMailboxReader
{
    public string Provider => MailboxProviders.Imap;

    public Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct) => ImapSession.OpenAsync(settings, folder, ct);

    public async Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct)
    {
        using var client = new ImapClient { Timeout = (int)settings.Timeout.TotalMilliseconds, CheckCertificateRevocation = true };
        try
        {
            await client.ConnectAsync(settings.Server, MailboxProviders.EffectivePort(Provider, settings.Security, settings.Port), MailKitRules.Socket(settings.Security), ct);
            await client.AuthenticateAsync(settings.UserName, settings.Secret, ct);
            var folders = client.PersonalNamespaces.Count > 0
                ? await client.GetFoldersAsync(client.PersonalNamespaces[0], cancellationToken: ct)
                : [];
            await client.DisconnectAsync(true, CancellationToken.None);
            return MailboxProbeResult.Success(Math.Max(folders.Count, 1)); // the inbox always exists, even when a server lists none
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return MailboxProbeResult.Failure(MailKitRules.CodeFor(ex));
        }
    }
}

/// <summary>POP3 through MailKit. Signs in and reads the message count only; POP3 has a single inbox and no folders (ADR 0024).</summary>
public sealed class Pop3MailboxReader : IMailboxReader
{
    public string Provider => MailboxProviders.Pop3;

    /// <summary>POP3 has one inbox: the folder setting is ignored.</summary>
    public Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct) => Pop3Session.OpenAsync(settings, ct);

    public async Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct)
    {
        using var client = new Pop3Client { Timeout = (int)settings.Timeout.TotalMilliseconds, CheckCertificateRevocation = true };
        try
        {
            await client.ConnectAsync(settings.Server, MailboxProviders.EffectivePort(Provider, settings.Security, settings.Port), MailKitRules.Socket(settings.Security), ct);
            await client.AuthenticateAsync(settings.UserName, settings.Secret, ct);
            _ = await client.GetMessageCountAsync(ct);
            await client.DisconnectAsync(true, CancellationToken.None);
            return MailboxProbeResult.Success(1);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return MailboxProbeResult.Failure(MailKitRules.CodeFor(ex));
        }
    }
}
