using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Verso.Application.Sftp;

namespace Verso.Application.Ftps;

/// <summary>
/// Creates or updates an FTPS connection (ADR 0064). <see cref="Key"/> is used on create only. <see cref="Password"/>: null keeps the stored one, a
/// value replaces it; <see cref="ClearPassword"/> removes it. It is never returned.
/// </summary>
public sealed record SaveFtpsConnectionRequest(
    string? Key, string? Name, string? Host, int? Port, string? UserName, string? Encryption, string? CertificateThumbprint, int? TimeoutSeconds,
    string? Password, bool? ClearPassword, bool? AllowReading, bool? AllowUploads = null);

/// <summary>An FTPS connection as the Configuration screen sees it. No password: only whether one is stored.</summary>
public sealed record FtpsConnectionDto(
    Guid Id, string Key, string Name, string Host, int Port, string UserName, string Encryption, string CertificateThumbprint, int TimeoutSeconds,
    bool IsActive, bool HasPassword, bool AllowReading, bool AllowUploads, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the FTPS connection dropdown of an FTPS folder input or an Upload to FTPS step: key, name and the two switches. Nothing else.</summary>
public sealed record FtpsConnectionOptionDto(string Key, string Name, bool AllowsReading, bool AllowsUploads);

/// <summary>
/// The state of a connection test: never the host, the login or the password. <see cref="PresentedThumbprint"/> is the SHA-256 of the server's (public)
/// certificate and <see cref="CertificateTrusted"/> whether the Worker's Windows trusts it for the host.
/// </summary>
public sealed record FtpsConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, string? PresentedThumbprint, bool? CertificateTrusted, int? EntryCount,
    DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What the client needs to connect, the password decrypted in memory only. <see cref="PinnedThumbprint"/> empty: the Windows trust store decides.</summary>
public sealed record FtpsSettings(string Host, int Port, string UserName, string Password, string Encryption, string PinnedThumbprint, TimeSpan Timeout)
{
    /// <summary>The password is never printed (a record's ToString would otherwise list it).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Port = {Port}, Encryption = {Encryption}, Password = [redacted]");
        return true;
    }
}

/// <summary>The result of trying a server: a code on failure, the number of entries on success, and the certificate the server showed (when it got that far).</summary>
public sealed record FtpsProbeResult(bool Ok, string? Code, string? Message, int? EntryCount, string? PresentedThumbprint, bool? CertificateTrusted)
{
    public static FtpsProbeResult Success(int? entryCount, string? thumbprint, bool? trusted) => new(true, null, null, entryCount, thumbprint, trusted);

    public static FtpsProbeResult Failure(string code, string? thumbprint = null, bool? trusted = null) =>
        new(false, code, FtpsMessages.For(code), null, thumbprint, trusted);
}

/// <summary>
/// The outcome of one upload (ADR 0080). <see cref="Message"/> is Verso's wording for <see cref="Code"/>, never the server's. <see cref="OutcomeUnknown"/>:
/// the rename was sent and not clearly answered, so the file may be in place (never retried). <see cref="Retryable"/>: nothing appeared under the final name.
/// </summary>
public sealed record FtpsUploadResult(string? Code, string? Message, bool OutcomeUnknown, bool Retryable, bool Replaced, long DurationMs)
{
    public bool Ok => Code is null;

    public static FtpsUploadResult Success(bool replaced, long durationMs) => new(null, null, false, false, replaced, durationMs);

    /// <summary>A failure that left nothing new under the final name.</summary>
    public static FtpsUploadResult Known(string code, bool retryable, long durationMs = 0) => new(code, FtpsMessages.For(code), false, retryable, false, durationMs);

    /// <summary>A failure after the rename was sent: the file may or may not be there.</summary>
    public static FtpsUploadResult Unknown(long durationMs = 0) => new("ftps.outcome_unknown", FtpsMessages.OutcomeUnknown, true, false, false, durationMs);
}

/// <summary>Worker side of the Upload to FTPS step: checks the connection, decrypts the password and uploads one file (Worker only).</summary>
public interface IFtpsUpload
{
    Task<FtpsUploadResult> RunAsync(string connectionKey, SftpUploadPlan plan, CancellationToken ct);
}

/// <summary>
/// Talks FTPS (FluentFTP, in <c>Verso.Ftp</c>, Worker only). It does NOT check the connection's switches or the allowed servers: only
/// <see cref="FtpsConnectionTestRunner"/>, <see cref="FtpsFolderPolling"/> and <see cref="FtpsUploadService"/> call it. It always resolves the host once, refuses
/// <see cref="SftpAddresses.IsBlocked"/> addresses, uses TLS 1.2 or 1.3 on the control and data connections and checks the certificate
/// (<see cref="FtpsCertificates.Check"/>) before signing in.
/// </summary>
public interface IFtpsClient
{
    /// <summary>Connects, checks the certificate, signs in and counts the login folder's entries. Nothing is written or moved.</summary>
    Task<FtpsProbeResult> ProbeAsync(FtpsSettings settings, CancellationToken ct);

    /// <summary>
    /// Connects, checks the certificate and signs in, for an FTPS folder poll. Throws <see cref="SftpInputException"/> (the folder input's exception,
    /// with an <c>ftps.</c> code) when it can't. The session is the folder input's protocol-neutral <see cref="ISftpFolderSession"/>.
    /// </summary>
    Task<ISftpFolderSession> OpenFolderAsync(FtpsSettings settings, CancellationToken ct);

    /// <summary>
    /// Writes the plan's content to its temporary name, checks its size, then renames it (ADR 0080, point 4). An FTP rename may replace a file, so without
    /// <see cref="SftpUploadPlan.Overwrite"/> the name is checked first, ignoring case. Failures are results, never exceptions (except cancellation).
    /// </summary>
    Task<FtpsUploadResult> UploadAsync(FtpsSettings settings, SftpUploadPlan plan, CancellationToken ct);
}

/// <summary>Verso's own wording for each code. Servers' messages can name paths, users or hosts, so they are never passed on.</summary>
public static class FtpsMessages
{
    public const string OutcomeUnknown =
        "The outcome is unknown: the file may or may not have been put in the folder. Check the FTPS folder, including for a file ending in .old (the previous version, moved aside), before running this step again.";

    public static string For(string code) => code switch
    {
        "ftps.login_failed" => "The server rejected the login or the password.",
        "ftps.certificate_mismatch" => "The server's certificate does not match the pinned thumbprint. Nothing was sent. A changed certificate can mean the connection is being intercepted: confirm the new thumbprint with the server's owner before pinning it.",
        "ftps.certificate_untrusted" => "The server's certificate is not trusted by the Worker's Windows for this host name. Nothing was sent. Pin its thumbprint after confirming it with the server's owner, or install the issuing certificate authority on the Worker.",
        "ftps.tls_not_available" => "The server did not agree to TLS 1.2 or 1.3. Verso never uses plain FTP.",
        "ftps.timeout" => "The server did not answer in time.",
        "ftps.unreachable" => "The server could not be reached. Check the name, the port, implicit or explicit TLS, and the network or firewall.",
        "ftps.blocked_address" => "The server resolves to an address Verso never connects to.",
        "ftps.server_not_allowed" => "The administrator has not allowed the Worker to connect to this server (FtpsConnections:AllowedServers).",
        "ftps.secret_unreadable" => "The stored password can't be read: there is none, or the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "ftps.protocol_error" => "The server's answer was not understood.",
        "ftps.permission_denied" => "The login may not list, read, write or move files in this folder.",
        "ftps.folder_not_found" => "The folder does not exist on the server. Verso does not create folders.",
        "ftps.connection_unavailable" => "The FTPS connection no longer exists or is switched off.",
        "ftps.reading_not_allowed" => "An administrator has not allowed workflows to read files on this server (Configuration, Connections).",
        "ftps.read_failed" => "The server refused to list, read or move a file.",
        "ftps.workflow_unavailable" => "The workflow is switched off or has no published version.",
        "ftps.run_not_started" => "A run could not be started for a file.",
        "ftps.uploads_not_allowed" => "An administrator has not allowed workflows to upload to this server (Configuration, Connections).",
        "ftps.file_exists" => "A file with this name is already in the folder, and the step says not to overwrite.",
        "ftps.data_connection_refused" => "Verso signed in, but the connection for the file was refused. A firewall may block the server's passive ports, or the server may require TLS session reuse.",
        "ftps.size_mismatch" => "The file on the server does not have the expected size after writing.",
        "ftps.size_unavailable" => "The server does not say how large the written file is, so the upload can't be checked. The file was not put in place.",
        "ftps.write_failed" => "The server refused to write or rename the file.",
        "ftps.outcome_unknown" => OutcomeUnknown,
        _ => "The FTPS server could not be used.",
    };
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface IFtpsConnectionTestJobs
{
    void Enqueue(Guid testId);
}

/// <summary>Optional limit set by the administrator on the Worker: when <see cref="AllowedServers"/> is not empty only these hosts may be connected to.</summary>
public sealed class FtpsConnectionOptions
{
    public const string Section = "FtpsConnections";
    public string[] AllowedServers { get; set; } = [];

    public bool Allows(string host) => AllowedServers.Length == 0 || AllowedServers.Contains(host, StringComparer.OrdinalIgnoreCase);
}

public static class FtpsConnectionContexts
{
    public static string Password(string key) => $"ftps-connection:{key}";
}

/// <summary>The rules of FTPS connection settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class FtpsRules
{
    public const string KeyPattern = SftpRules.KeyPattern;
    public const string ThumbprintPattern = "^[0-9A-F]{64}$";
    public const int ExplicitPort = 21;
    public const int ImplicitPort = 990;
    public const int MaxPasswordLength = 1024;

    public static readonly IReadOnlyList<string> Encryptions = [Domain.Connections.FtpsConnection.Explicit, Domain.Connections.FtpsConnection.Implicit];

    public static bool IsValidKey(string? key) => SftpRules.IsValidKey(key);

    /// <summary>A host name or address: no user, port, path, spaces or quotes.</summary>
    public static bool IsValidHost(string? host) => SftpRules.IsValidHost(host);

    public static bool IsValidThumbprint(string? thumbprint) => thumbprint is not null && ThumbprintRegex().IsMatch(thumbprint);

    /// <summary>A pasted thumbprint in any common form (<c>AB:CD:…</c>, spaces, lower case) as 64 upper-case hex characters; empty stays empty.</summary>
    public static string NormaliseThumbprint(string? thumbprint) =>
        new string((thumbprint ?? "").Where(c => c is not (':' or ' ' or '-' or '\t')).ToArray()).ToUpperInvariant();

    [GeneratedRegex(ThumbprintPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ThumbprintRegex();
}

/// <summary>
/// The certificate check of ADR 0064, point 2, kept out of the FTP client so it can be tested. A pinned thumbprint decides alone (a self-signed
/// certificate is fine when it is the pinned one); without one, the certificate must chain to a root the Worker trusts and name the host.
/// </summary>
public static class FtpsCertificates
{
    /// <summary>The SHA-256 of the certificate, 64 upper-case hex characters.</summary>
    public static string Thumbprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    /// <summary>Null when the certificate is accepted, otherwise <c>ftps.certificate_mismatch</c> (pinned) or <c>ftps.certificate_untrusted</c>.</summary>
    public static string? Check(X509Certificate2 certificate, string host, string pinnedThumbprint, Func<X509Certificate2, string, bool> trusted)
    {
        ArgumentNullException.ThrowIfNull(trusted);
        var pinned = FtpsRules.NormaliseThumbprint(pinnedThumbprint);
        if (pinned.Length > 0)
        {
            return string.Equals(Thumbprint(certificate), pinned, StringComparison.Ordinal) ? null : "ftps.certificate_mismatch";
        }

        return trusted(certificate, host) ? null : "ftps.certificate_untrusted";
    }

    /// <summary>
    /// Whether Windows trusts the certificate for <paramref name="host"/>: it chains to a trusted root, is valid now, is meant for server authentication
    /// and names the host. Revocation is checked online; an unknown revocation status (no access to the list) is accepted.
    /// </summary>
    public static bool IsTrustedBySystem(X509Certificate2 certificate, string host)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(10);
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreEndRevocationUnknown
                                              | X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown
                                              | X509VerificationFlags.IgnoreCtlSignerRevocationUnknown
                                              | X509VerificationFlags.IgnoreRootRevocationUnknown;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
        try
        {
            return chain.Build(certificate) && certificate.MatchesHostname(host);
        }
        finally
        {
            foreach (var element in chain.ChainElements)
            {
                if (!ReferenceEquals(element.Certificate, certificate))
                {
                    element.Certificate.Dispose();
                }
            }
        }
    }
}
