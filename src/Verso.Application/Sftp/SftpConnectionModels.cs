using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Verso.Application.Sftp;

/// <summary>
/// Creates or updates an SFTP connection (ADR 0040). <see cref="Key"/> and <see cref="AuthMethod"/> are used on create only. <see cref="Secret"/> (the
/// password or the private key) and <see cref="Passphrase"/>: null keeps the stored one, a value replaces it; <see cref="ClearSecret"/> /
/// <see cref="ClearPassphrase"/> remove it. Neither is ever returned.
/// </summary>
public sealed record SaveSftpConnectionRequest(
    string? Key, string? Name, string? Host, int? Port, string? UserName, string? AuthMethod, string? HostKeyFingerprint, int? TimeoutSeconds,
    string? Secret, bool? ClearSecret, string? Passphrase, bool? ClearPassphrase, bool? AllowUploads, bool? AllowReading = null);

/// <summary>An SFTP connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record SftpConnectionDto(
    Guid Id, string Key, string Name, string Host, int Port, string UserName, string AuthMethod, string HostKeyFingerprint, int TimeoutSeconds,
    bool IsActive, bool HasSecret, bool HasPassphrase, bool AllowUploads, bool AllowReading, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in an SFTP connection dropdown (Upload to SFTP, SFTP folder input): key, name and the two switches. Nothing else.</summary>
public sealed record SftpConnectionOptionDto(string Key, string Name, bool AllowsUploads, bool AllowsReading);

/// <summary>The state of a connection test: never the host, the login or the secret. <see cref="PresentedFingerprint"/> is the server's (public) host key fingerprint.</summary>
public sealed record SftpConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, string? PresentedFingerprint, int? EntryCount,
    DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>
/// What the client needs to connect, secret and passphrase decrypted in memory only. <see cref="PinnedFingerprint"/> empty: the client reads the host key,
/// reports it and stops before signing in (test only).
/// </summary>
public sealed record SftpSettings(
    string Host, int Port, string UserName, string AuthMethod, string Secret, string? Passphrase, string PinnedFingerprint, TimeSpan Timeout)
{
    /// <summary>The secret and the passphrase are never printed (a record's ToString would otherwise list them).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Port = {Port}, AuthMethod = {AuthMethod}, Secret = [redacted], Passphrase = [redacted]");
        return true;
    }
}

/// <summary>The result of trying a server: a code on failure, the number of root entries on success, and the host key the server showed either way (when it got that far).</summary>
public sealed record SftpProbeResult(bool Ok, string? Code, string? Message, int? EntryCount, string? PresentedFingerprint)
{
    public static SftpProbeResult Success(int? entryCount, string? fingerprint) => new(true, null, null, entryCount, fingerprint);

    public static SftpProbeResult Failure(string code, string? fingerprint = null) => new(false, code, SftpMessages.For(code), null, fingerprint);
}

/// <summary>
/// One file to put on the server: the bytes are written to <see cref="TempName"/> in <see cref="Folder"/> and renamed to <see cref="FileName"/>.
/// <see cref="Overwrite"/> false: an existing file is never replaced (<c>sftp.file_exists</c>).
/// </summary>
public sealed record SftpUploadPlan(string Folder, string FileName, string TempName, byte[] Content, bool Overwrite)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Folder = {Folder}, FileName = {FileName}, TempName = {TempName}, Content = [{Content.Length} bytes], Overwrite = {Overwrite}");
        return true;
    }
}

/// <summary>
/// The outcome of one upload. <see cref="Message"/> is Verso's wording for <see cref="Code"/>, never the server's. <see cref="OutcomeUnknown"/>: the rename
/// was sent, so the file may be in place (never retried). <see cref="Retryable"/>: nothing appeared under the final name, trying again is safe.
/// </summary>
public sealed record SftpUploadResult(string? Code, string? Message, bool OutcomeUnknown, bool Retryable, bool Replaced, long DurationMs)
{
    public bool Ok => Code is null;

    public static SftpUploadResult Success(bool replaced, long durationMs) => new(null, null, false, false, replaced, durationMs);

    /// <summary>A failure before the rename: nothing under the final name. <paramref name="retryable"/> for network trouble, not for configuration faults.</summary>
    public static SftpUploadResult Known(string code, bool retryable, long durationMs = 0) => new(code, SftpMessages.For(code), false, retryable, false, durationMs);

    /// <summary>A failure after the rename was sent: the file may or may not be there.</summary>
    public static SftpUploadResult Unknown(long durationMs = 0) => new("sftp.outcome_unknown", SftpMessages.OutcomeUnknown, true, false, false, durationMs);
}

/// <summary>Worker side of the Upload to SFTP step: checks the connection, decrypts the secret and uploads one file (Worker only).</summary>
public interface ISftpUpload
{
    Task<SftpUploadResult> RunAsync(string connectionKey, SftpUploadPlan plan, CancellationToken ct);
}

/// <summary>
/// Talks SFTP (SSH.NET, in <c>Verso.Sftp</c>, Worker only). It does NOT check the "Allow uploads" switch, the allowed servers or whether a fingerprint
/// is pinned: only <see cref="SftpUploadService"/>, <see cref="SftpConnectionTestRunner"/> and <see cref="SftpFolderPolling"/> (which checks the "Allow
/// workflows to read files" switch, ADR 0044) call it, and nothing else may (SftpUploadTests checks the
/// engine reaches it only through <see cref="ISftpUpload"/>). It always resolves the host once, refuses <see cref="SftpAddresses.IsBlocked"/> addresses
/// and compares the host key before signing in.
/// </summary>
public interface ISftpClient
{
    /// <summary>Connects, checks the host key, signs in and counts the root folder's entries. With no pinned fingerprint it stops after reading the host key.</summary>
    Task<SftpProbeResult> ProbeAsync(SftpSettings settings, CancellationToken ct);

    /// <summary>Writes <see cref="SftpUploadPlan.Content"/> to the temporary name, checks its size, then renames it (ADR 0040, point 5).</summary>
    Task<SftpUploadResult> UploadAsync(SftpSettings settings, SftpUploadPlan plan, CancellationToken ct);

    /// <summary>Connects, checks the pinned host key and signs in, for an SFTP folder poll (ADR 0044). Throws <see cref="SftpInputException"/> when it can't.</summary>
    Task<ISftpFolderSession> OpenFolderAsync(SftpSettings settings, CancellationToken ct);
}

/// <summary>Verso's own wording for each code. Servers' messages can name paths, users or hosts, so they are never passed on.</summary>
public static class SftpMessages
{
    public const string OutcomeUnknown =
        "The outcome is unknown: the file may or may not have been put in the folder. Check the SFTP folder before running this step again.";

    public static string For(string code) => code switch
    {
        "sftp.login_failed" => "The server rejected the login, the password or the key.",
        "sftp.host_key_mismatch" => "The server's host key does not match the pinned fingerprint. Nothing was sent. A changed key can mean the connection is being intercepted: confirm the new key with the server's owner before pinning it.",
        "sftp.host_key_not_pinned" => "No host key fingerprint is pinned for this connection. Compare the server's fingerprint with the one its owner gave you, then pin it.",
        "sftp.timeout" => "The server did not answer in time.",
        "sftp.unreachable" => "The server could not be reached. Check the name, the port and the network or firewall.",
        "sftp.blocked_address" => "The server resolves to an address Verso never connects to.",
        "sftp.server_not_allowed" => "The administrator has not allowed the Worker to connect to this server (SftpConnections:AllowedServers).",
        "sftp.secret_unreadable" => "The stored password or key can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "sftp.key_invalid" => "The stored private key can't be read (wrong format or wrong passphrase).",
        "sftp.protocol_error" => "The server's answer was not understood.",
        "sftp.permission_denied" => "The login may not write to this folder.",
        "sftp.folder_not_found" => "The folder does not exist on the server. Verso does not create folders.",
        "sftp.file_exists" => "A file with this name is already in the folder, and the step says not to overwrite.",
        "sftp.size_mismatch" => "The file on the server does not have the expected size after writing.",
        "sftp.write_failed" => "The server refused to write the file.",
        "sftp.connection_unavailable" => "The SFTP connection no longer exists or is switched off.",
        "sftp.uploads_not_allowed" => "An administrator has not allowed workflows to upload to this server (Configuration, Connections).",
        "sftp.reading_not_allowed" => "An administrator has not allowed workflows to read files on this server (Configuration, Connections).",
        "sftp.read_failed" => "The server refused to list, read or move a file.",
        "sftp.workflow_unavailable" => "The workflow is switched off or has no published version.",
        "sftp.run_not_started" => "A run could not be started for a file.",
        "sftp.outcome_unknown" => OutcomeUnknown,
        _ => "The SFTP server could not be used.",
    };
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface ISftpConnectionTestJobs
{
    void Enqueue(Guid testId);
}

/// <summary>Optional limit set by the administrator on the Worker: when <see cref="AllowedServers"/> is not empty only these hosts may be connected to.</summary>
public sealed class SftpConnectionOptions
{
    public const string Section = "SftpConnections";
    public string[] AllowedServers { get; set; } = [];

    public bool Allows(string host) => AllowedServers.Length == 0 || AllowedServers.Contains(host, StringComparer.OrdinalIgnoreCase);
}

public static class SftpConnectionContexts
{
    public static string Secret(string key) => $"sftp-connection:{key}";

    public static string Passphrase(string key) => $"sftp-connection-passphrase:{key}";
}

/// <summary>The addresses the Worker never connects to (ADR 0040, point 3). Loopback is allowed: an administrator types the host.</summary>
public static class SftpAddresses
{
    public static bool IsBlocked(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return (b[0] == 169 && b[1] == 254) || b[0] >= 224 || b[0] == 0; // link-local (cloud metadata), multicast and reserved, "this network"
        }

        return address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal;
    }
}

/// <summary>The rules of SFTP connection settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class SftpRules
{
    public const string KeyPattern = "^[a-z0-9][a-z0-9-]{1,63}$";
    public const string FingerprintPattern = "^SHA256:[A-Za-z0-9+/]{43}$";
    public const int MaxSecretLength = 16 * 1024;
    public const int MaxPassphraseLength = 1024;
    public const int DefaultPort = 22;

    public static readonly IReadOnlyList<string> AuthMethods = [Domain.Connections.SftpConnection.Password, Domain.Connections.SftpConnection.PrivateKey];

    public static bool IsValidKey(string? key) => key is not null && KeyRegex().IsMatch(key);

    /// <summary>A host name or address: no user, port, path, spaces or quotes.</summary>
    public static bool IsValidHost(string? host) => host is { Length: > 0 and <= 255 } && HostRegex().IsMatch(host);

    public static bool IsValidFingerprint(string? fingerprint) => fingerprint is not null && FingerprintRegex().IsMatch(fingerprint);

    /// <summary>The fingerprint as <c>ssh-keygen -lf</c> prints it: <c>SHA256:</c> and the unpadded base64 of the SHA-256 of the key blob.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> hostKeyBlob) =>
        "SHA256:" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(hostKeyBlob)).TrimEnd('=');

    /// <summary>A pasted fingerprint, tolerating surrounding spaces and padding: <c>SHA256:abc=</c> becomes <c>SHA256:abc</c>.</summary>
    public static string NormaliseFingerprint(string? fingerprint)
    {
        var text = (fingerprint ?? "").Trim();
        return text.Length == 0 ? "" : text.TrimEnd('=');
    }

    /// <summary>A private key in OpenSSH or PEM form (it is parsed only in the Worker).</summary>
    public static bool LooksLikePrivateKey(string secret) =>
        secret.Contains("-----BEGIN ", StringComparison.Ordinal) && secret.Contains("PRIVATE KEY-----", StringComparison.Ordinal);

    [GeneratedRegex(KeyPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-_]*[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostRegex();

    [GeneratedRegex(FingerprintPattern, RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintRegex();
}
