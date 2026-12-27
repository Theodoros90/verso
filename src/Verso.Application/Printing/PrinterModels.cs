using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Ftps;
using Verso.Application.Sftp;
using Verso.Domain.Connections;

namespace Verso.Application.Printing;

/// <summary>
/// Creates or updates a printer connection (ADR 0084). <see cref="Key"/> is used on create only. <see cref="Password"/>: null keeps the stored one, a value
/// replaces it; <see cref="ClearPassword"/> removes it. It is never returned.
/// </summary>
public sealed record SavePrinterConnectionRequest(
    string? Key, string? Name, string? Host, int? Port, string? Path, string? CertificateThumbprint, string? AuthType, string? UserName, int? TimeoutSeconds,
    string? Password, bool? ClearPassword, bool? AllowPrinting);

/// <summary>What a printer offers, in the step's own words: papers <c>a4</c>…, sides <c>one-sided</c>…, its trays by the printer's names.</summary>
public sealed record PrinterCapabilitiesDto(
    bool AcceptsPdf, bool AcceptingJobs, IReadOnlyList<string> Papers, IReadOnlyList<string> Trays, IReadOnlyList<string> Sides, IReadOnlyList<string> Colors, int MaxCopies);

/// <summary>A printer connection as the Configuration screen sees it. No password: only whether one is stored.</summary>
public sealed record PrinterConnectionDto(
    Guid Id, string Key, string Name, string Host, int Port, string Path, string CertificateThumbprint, string AuthType, string UserName, int TimeoutSeconds,
    bool IsActive, bool HasPassword, bool AllowPrinting, PrinterCapabilitiesDto? Capabilities, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the printer dropdown of a Print document step. Never the host or the login.</summary>
public sealed record PrinterConnectionOptionDto(string Key, string Name, bool AllowsPrinting, PrinterCapabilitiesDto? Capabilities);

/// <summary>The state of a connection test: never the host, the login or the password.</summary>
public sealed record PrinterConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, string? PresentedThumbprint, bool? CertificateTrusted, PrinterCapabilitiesDto? Capabilities,
    DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What the client needs to reach a printer, the password decrypted in memory only. <see cref="PinnedThumbprint"/> empty: the Windows trust store decides.</summary>
public sealed record PrinterSettings(string Host, int Port, string Path, string PinnedThumbprint, string? UserName, string? Password, TimeSpan Timeout)
{
    /// <summary>The login and password are never printed (a record's ToString would otherwise list them).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Port = {Port}, Password = [redacted]");
        return true;
    }
}

/// <summary>One job: the PDF and how to print it, in the step's words. An empty tray, and <c>printer-default</c>, leave the choice to the printer.</summary>
public sealed record PrintPlan(string JobName, byte[] Pdf, int Copies, string Sides, string Paper, string Tray, string Color);

/// <summary>The result of asking a printer what it offers, and the certificate it showed (when it got that far).</summary>
public sealed record PrinterProbeResult(string? Code, PrinterCapabilitiesDto? Capabilities, string? PresentedThumbprint, bool? CertificateTrusted)
{
    public bool Ok => Code is null;
}

/// <summary>
/// The outcome of sending one job. <see cref="OutcomeUnknown"/>: it was sent and not clearly answered, so it may print (never retried).
/// <see cref="Retryable"/>: the printer has no job. <see cref="Changed"/>: the printer took the job but changed one of its options.
/// </summary>
public sealed record PrintResult(string? Code, bool OutcomeUnknown, bool Retryable, int? JobId, bool Changed)
{
    public bool Ok => Code is null;

    public static PrintResult Accepted(int? jobId, bool changed = false) => new(null, false, false, jobId, changed);

    public static PrintResult Known(string code, bool retryable = false) => new(code, false, retryable, null, false);

    public static PrintResult Unknown() => new("print.outcome_unknown", true, false, null, false);
}

public enum PrinterJobState
{
    /// <summary>Waiting or printing.</summary>
    Open,
    /// <summary>Open, but the printer has stopped (out of paper, a jam, switched to pause).</summary>
    NeedsAttention,
    Completed,
    Cancelled,
    Aborted,
    /// <summary>The printer no longer knows the job.</summary>
    Gone,
}

/// <summary>The state of a job, or a code when the printer couldn't be asked.</summary>
public sealed record PrintJobStatus(PrinterJobState State, string? Code)
{
    public static PrintJobStatus Of(PrinterJobState state) => new(state, null);

    public static PrintJobStatus Failed(string code) => new(PrinterJobState.Open, code);
}

/// <summary>
/// Talks IPP over TLS to one printer (Worker only). It does NOT check the connection's switch or the allowed servers: only <see cref="PrinterConnectionTestRunner"/>
/// and <see cref="PrintDocumentService"/> call it. Failures are results, never exceptions (except cancellation).
/// </summary>
public interface IPrinterClient
{
    /// <summary>Asks for the printer's attributes. Nothing is printed.</summary>
    Task<PrinterProbeResult> ProbeAsync(PrinterSettings settings, CancellationToken ct);

    /// <summary>Checks that the printer can do what the plan says, has it validated, then sends exactly one Print-Job.</summary>
    Task<PrintResult> PrintAsync(PrinterSettings settings, PrintPlan plan, CancellationToken ct);

    Task<PrintJobStatus> JobStatusAsync(PrinterSettings settings, int jobId, CancellationToken ct);
}

/// <summary>Worker side of the Print document step: checks the connection, decrypts the password last and sends one job.</summary>
public interface IPrintDocuments
{
    Task<PrintResult> RunAsync(string connectionKey, PrintPlan plan, CancellationToken ct);
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface IPrinterConnectionTestJobs
{
    void Enqueue(Guid testId);
}

/// <summary>Optional limit set by the administrator on the Worker: when <see cref="AllowedServers"/> is not empty only these hosts may be connected to.</summary>
public sealed class PrinterConnectionOptions
{
    public const string Section = "PrinterConnections";
    public string[] AllowedServers { get; set; } = [];

    public bool Allows(string host) => AllowedServers.Length == 0 || AllowedServers.Contains(host, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Verso's own wording for each code. A printer's messages are never passed on.</summary>
public static class PrintMessages
{
    public const string OutcomeUnknown = "The outcome is unknown: the document may or may not have been printed. Check the printer for the job before running this step again.";

    public static string For(string code) => code switch
    {
        "print.connection_unavailable" => "The printer connection no longer exists or is switched off.",
        "print.not_allowed" => "An administrator has not allowed workflows to print on this printer (Configuration, Connections).",
        "print.server_not_allowed" => "The administrator has not allowed the Worker to connect to this printer (PrinterConnections:AllowedServers).",
        "print.blocked_address" => "The printer's name resolves to an address Verso never connects to.",
        "print.secret_unreadable" => "The stored password can't be read: there is none, or the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "print.unreachable" => "The printer could not be reached. Check its name, the port and the network or firewall.",
        "print.timeout" => "The printer did not answer in time.",
        "print.tls_failed" => "The printer did not agree to TLS 1.2 or 1.3 on this port. Verso never prints without encryption.",
        "print.certificate_mismatch" => "The printer's certificate does not match the pinned thumbprint. Nothing was sent. Confirm the new thumbprint with the printer's owner before pinning it.",
        "print.certificate_untrusted" => "The printer's certificate is not trusted by the Worker's Windows for this host name. Nothing was sent. Pin its thumbprint after confirming it with the printer's owner.",
        "print.unauthorized" => "The printer refused the login, or needs one.",
        "print.path_not_found" => "The printer has nothing at this path. Check the connection's path, such as /ipp/print.",
        "print.protocol_error" => "The printer's answer was not understood.",
        "print.printer_error" => "The printer reported an error of its own.",
        "print.pdf_not_supported" => "The printer does not accept PDF documents.",
        "print.option_not_supported" => "The printer does not support one of the step's settings (copies, sides, paper, tray or colour).",
        "print.not_accepting" => "The printer is not taking jobs at the moment.",
        "print.rejected" => "The printer refused the job.",
        "print.job_cancelled" => "The job was cancelled at the printer.",
        "print.job_aborted" => "The printer gave the job up.",
        "print.result_unknown" => "The printer took the job but no longer knows it, so its result is unknown.",
        "print.not_finished" => "The job had not finished when the time limit passed. Verso did not cancel it.",
        "print.outcome_unknown" => OutcomeUnknown,
        _ => "The printer could not be used.",
    };
}

/// <summary>The rules of printer connection settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class PrinterRules
{
    public const string KeyPattern = SftpRules.KeyPattern;
    public const int DefaultPort = 631;
    public const string DefaultPath = "/ipp/print";
    public const int MaxPathLength = 200;
    public const int MaxPasswordLength = 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsValidKey(string? key) => SftpRules.IsValidKey(key);

    public static bool IsValidHost(string? host) => SftpRules.IsValidHost(host);

    /// <summary>An absolute path without a query, fragment, backslash or a '.' / '..' part, also when written as %2e.</summary>
    public static bool IsValidPath(string? path) =>
        path is { Length: > 0 and <= MaxPathLength } && PathRegex().IsMatch(path)
        && !path.Split('/').Any(s => Uri.UnescapeDataString(s) is "." or ".." || Uri.UnescapeDataString(s).AsSpan().IndexOfAny('/', '\\') >= 0);

    public static string PasswordContext(string key) => $"printer-connection:{key}";

    public static string Write(PrinterCapabilitiesDto capabilities) => JsonSerializer.Serialize(capabilities, Json);

    public static PrinterCapabilitiesDto? Read(string? json) => json is null ? null : JsonSerializer.Deserialize<PrinterCapabilitiesDto>(json, Json);

    [GeneratedRegex(@"^/([A-Za-z0-9._~/-]|%[0-9A-Fa-f]{2})*$", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();
}

/// <summary>The checks before any connection (ADR 0084, point 3), in order; the password is decrypted last, and only when everything else passed.</summary>
internal static class PrinterConnectionChecks
{
    public static (PrinterSettings? Settings, string? Code) Settings(PrinterConnection? connection, PrinterConnectionOptions options, Mail.ISecretProtector secrets, bool requirePrinting)
    {
        if (connection is null || !connection.IsActive)
        {
            return (null, "print.connection_unavailable");
        }

        if (requirePrinting && !connection.AllowPrinting)
        {
            return (null, "print.not_allowed");
        }

        if (!options.Allows(connection.Host) || !PrinterRules.IsValidHost(connection.Host) || !PrinterRules.IsValidPath(connection.Path))
        {
            return (null, "print.server_not_allowed");
        }

        if (connection.CertificateThumbprint.Length > 0 && !FtpsRules.IsValidThumbprint(connection.CertificateThumbprint))
        {
            return (null, "print.certificate_mismatch"); // a stored value the save rules would refuse never matches anything
        }

        string? password = null;
        if (connection.AuthType != PrinterConnection.AuthNone)
        {
            password = connection.PasswordProtected is null ? null : secrets.Unprotect(connection.PasswordProtected, PrinterRules.PasswordContext(connection.Key));
            if (string.IsNullOrEmpty(password))
            {
                return (null, "print.secret_unreadable");
            }
        }

        return (new PrinterSettings(connection.Host, connection.Port, connection.Path, connection.CertificateThumbprint, password is null ? null : connection.UserName, password,
            TimeSpan.FromSeconds(Math.Clamp(connection.TimeoutSeconds, 1, 120))), null);
    }
}
