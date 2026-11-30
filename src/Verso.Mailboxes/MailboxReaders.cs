using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

public static class MailboxReaderRegistration
{
    /// <summary>
    /// Worker only: registers the Microsoft 365, Gmail, IMAP and POP3 readers (ADR 0024). The optional <c>MailboxConnections:AllowedServers</c> limit is registered
    /// by <c>AddVersoMailboxConnections</c> in Infrastructure. The API never calls this, so it never loads MailKit.
    /// </summary>
    public static IServiceCollection AddVersoMailboxReaders(this IServiceCollection services)
    {
        services.AddSingleton<IMailboxReader>(_ => new GraphMailboxReader());
        services.AddSingleton<IMailboxReader>(_ => new GmailMailboxReader());
        services.AddSingleton<IMailboxReader, ImapMailboxReader>();
        services.AddSingleton<IMailboxReader, Pop3MailboxReader>();
        services.AddSingleton<MailboxReaders>();
        return services;
    }
}
