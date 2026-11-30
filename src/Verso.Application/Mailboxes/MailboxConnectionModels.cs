using System.Text.RegularExpressions;

namespace Verso.Application.Mailboxes;

/// <summary>
/// Creates or updates a mailbox connection (ADR 0024). <see cref="Key"/> and <see cref="Provider"/> are used on create only. Fields a provider
/// does not use are ignored and stored empty. <see cref="Secret"/>: null keeps the stored one, a value replaces it; <see cref="ClearSecret"/> removes it.
/// The secret is never returned.
/// </summary>
public sealed record SaveMailboxConnectionRequest(
    string? Key, string? Provider, string? Name, string? Address, string? Server, int? Port, string? Security, string? UserName, string? TenantId,
    string? ClientId, int? TimeoutSeconds, string? Secret, bool? ClearSecret, bool? AllowReading);

/// <summary>A mailbox connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record MailboxConnectionDto(
    Guid Id, string Key, string Provider, string Name, string Address, string Server, int Port, string Security, string UserName, string TenantId,
    string ClientId, int TimeoutSeconds, bool IsActive, bool HasSecret, bool AllowReading, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the Email inbox step's connection dropdown: key, name, provider and whether reading is allowed. Nothing else.</summary>
public sealed record MailboxConnectionOptionDto(string Key, string Name, string Provider, bool AllowsReading);

/// <summary>The state of a connection test. Never carries the address, the server, the login or the secret.</summary>
public sealed record MailboxConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, int? FolderCount, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What a reader needs to connect, secret decrypted in memory only. <see cref="Port"/> 0 means the provider's default.</summary>
public sealed record MailboxSettings(
    string Provider, string Address, string Server, int Port, string Security, string UserName, string TenantId, string ClientId, string Secret, TimeSpan Timeout);

/// <summary>The result of trying a mailbox: a code and a safe message on failure, the number of folders on success.</summary>
public sealed record MailboxProbeResult(bool Ok, string? Code, string? Message, int? FolderCount)
{
    public static MailboxProbeResult Success(int? folderCount) => new(true, null, null, folderCount);

    /// <summary>A failure with Verso's own wording for <paramref name="code"/> (never the provider's text).</summary>
    public static MailboxProbeResult Failure(string code) => new(false, code, MailboxProbeMessages.For(code), null);
}

/// <summary>
/// Reads one kind of mailbox. Registered in the Worker only (<c>Verso.Mailboxes</c>); the API never opens a mailbox. For now it can only sign in and
/// list folders (Test connection). Never returns the address, the login, the server or the secret in a message.
/// </summary>
public interface IMailboxReader
{
    /// <summary>One of the <see cref="MailboxProviders"/> values.</summary>
    string Provider { get; }

    /// <summary>Signs in and lists the folders only: no message is read or changed.</summary>
    Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct);

    /// <summary>Signs in and opens <paramref name="folder"/> for the Email inbox poll. Throws <see cref="MailboxException"/> with Verso's code on failure.</summary>
    Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct);
}

/// <summary>Picks the reader of a provider. A provider with no registered reader is a failed test (<c>mailbox.provider_unavailable</c>).</summary>
public sealed class MailboxReaders(IEnumerable<IMailboxReader> readers)
{
    public Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct) =>
        readers.FirstOrDefault(r => r.Provider == settings.Provider) is { } reader
            ? reader.ProbeAsync(settings, ct)
            : Task.FromResult(MailboxProbeResult.Failure("mailbox.provider_unavailable"));

    public Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct) =>
        readers.FirstOrDefault(r => r.Provider == settings.Provider) is { } reader
            ? reader.OpenAsync(settings, folder, ct)
            : throw new MailboxException("mailbox.provider_unavailable");
}

/// <summary>Verso's own wording for each failure code. Providers' messages can name the mailbox, the tenant or the login, so they are never passed on.</summary>
public static class MailboxProbeMessages
{
    public static string For(string code) => code switch
    {
        "mailbox.login_failed" => "The provider rejected the login, the password or the secret.",
        "mailbox.access_denied" => "The login was accepted but may not read this mailbox. Check the application's permissions or access policy for it.",
        "mailbox.not_found" => "The mailbox was not found. Check the address.",
        "mailbox.timeout" => "The server did not answer in time.",
        "mailbox.unreachable" => "The server could not be reached. Check the name, the port and the network or firewall.",
        "mailbox.certificate_untrusted" => "The server's certificate is not trusted. Install its certificate authority on the Worker server.",
        "mailbox.blocked_address" => "The server resolves to an address Verso never connects to.",
        "mailbox.secret_invalid" => "The stored secret is not in the expected form (for Gmail: the service-account key as JSON).",
        "mailbox.protocol_error" => "The server's answer was not understood.",
        "mailbox.provider_unavailable" => "This mailbox type is not available on the Worker.",
        "mailbox.folder_not_found" => "The folder named in the Email inbox step does not exist in this mailbox.",
        "mailbox.reading_not_allowed" => "An administrator has not allowed workflows to read this mailbox (Configuration, Connections).",
        "mailbox.connection_unavailable" => "The mailbox connection no longer exists or is switched off.",
        "mailbox.secret_unreadable" => "The stored secret can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "mailbox.server_not_allowed" => "The administrator has not allowed the Worker to connect to this server (MailboxConnections:AllowedServers).",
        "mailbox.setting_invalid" => "The step says to delete processed messages, which only a POP3 mailbox allows.",
        "mailbox.workflow_unavailable" => "The workflow is inactive or has no published version, so no run can start.",
        "mailbox.run_not_started" => "A run could not be started for a message.",
        _ => "The mailbox could not be opened.",
    };
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface IMailboxConnectionTestJobs
{
    void Enqueue(Guid testId);
}

/// <summary>Optional limit set by the administrator on the Worker: when <see cref="AllowedServers"/> is not empty only these IMAP / POP3 hosts may be connected to.</summary>
public sealed class MailboxConnectionOptions
{
    public const string Section = "MailboxConnections";
    public string[] AllowedServers { get; set; } = [];
}

public static class MailboxConnectionContexts
{
    public static string For(string key) => $"mailbox-connection:{key}";
}

/// <summary>The mailbox types Verso can read (ADR 0024) and the rules that differ between them. EWS is deliberately not supported.</summary>
public static partial class MailboxProviders
{
    public const string Microsoft365 = "microsoft-365";
    public const string Gmail = "gmail";
    public const string Imap = "imap";
    public const string Pop3 = "pop3";

    public const string Tls = "tls";
    public const string StartTls = "starttls";

    public const string KeyPattern = "^[a-z0-9][a-z0-9-]{1,63}$";

    public static readonly IReadOnlyList<string> All = [Microsoft365, Gmail, Imap, Pop3];

    public static bool IsValid(string? provider) => provider is not null && All.Contains(provider, StringComparer.Ordinal);

    public static bool IsValidKey(string? key) => key is not null && KeyRegex().IsMatch(key);

    /// <summary>IMAP and POP3 connect to a server the administrator names; Microsoft 365 and Gmail use fixed hosts.</summary>
    public static bool UsesServer(string provider) => provider is Imap or Pop3;

    public static int DefaultPort(string provider, string security) => provider switch
    {
        Imap => security == StartTls ? 143 : 993,
        Pop3 => security == StartTls ? 110 : 995,
        _ => 0,
    };

    public static int EffectivePort(string provider, string security, int port) => port > 0 ? port : DefaultPort(provider, security);

    public static string DisplayName(string provider) => provider switch
    {
        Microsoft365 => "Microsoft 365",
        Gmail => "Gmail / Google Workspace",
        Imap => "IMAP",
        Pop3 => "POP3",
        _ => provider,
    };

    /// <summary>A plain mailbox address: no display name, no spaces.</summary>
    public static bool IsValidAddress(string? address) => address is { Length: >= 3 and <= 254 } && AddressRegex().IsMatch(address);

    /// <summary>A host name or address: no spaces, quotes, slashes or other characters that could change what is connected to.</summary>
    public static bool IsValidServer(string? server) => server is { Length: > 0 and <= 255 } && HostRegex().IsMatch(server);

    /// <summary>A directory or application id (a GUID) for Microsoft 365.</summary>
    public static bool IsValidGuid(string? value) => value is { Length: 36 } && Guid.TryParse(value, out _);

    [GeneratedRegex(KeyPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9]([A-Za-z0-9.\-]*[A-Za-z0-9])?\.[A-Za-z]{2,}$", RegexOptions.CultureInvariant)]
    private static partial Regex AddressRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-_]*[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostRegex();
}
