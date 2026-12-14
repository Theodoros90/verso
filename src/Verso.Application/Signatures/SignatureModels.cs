using System.Text.RegularExpressions;

namespace Verso.Application.Signatures;

/// <summary>
/// Creates or updates an e-signature connection (ADR 0042). <see cref="Key"/> is used on create only. <see cref="PrivateKey"/>: null keeps the stored
/// one, a value replaces it; <see cref="ClearPrivateKey"/> removes it. It is never returned. The three ids are GUIDs as DocuSign shows them.
/// </summary>
public sealed record SaveSignatureConnectionRequest(
    string? Key, string? Name, string? Environment, string? IntegrationKey, string? UserId, string? AccountId, int? TimeoutSeconds,
    string? PrivateKey, bool? ClearPrivateKey, bool? AllowSending);

/// <summary>An e-signature connection as the Configuration screen sees it. No key: only whether one is stored.</summary>
public sealed record SignatureConnectionDto(
    Guid Id, string Key, string Name, string Environment, Guid IntegrationKey, Guid UserId, Guid AccountId, int TimeoutSeconds,
    bool IsActive, bool HasPrivateKey, bool AllowSending, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the Request e-signature step's connection dropdown: key, name and whether sending is allowed. Nothing else.</summary>
public sealed record SignatureConnectionOptionDto(string Key, string Name, bool AllowsSending);

/// <summary>The state of a connection test: never the ids or the key. <see cref="AccountName"/> is the DocuSign account's name.</summary>
public sealed record SignatureConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, string? AccountName, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What the client needs to sign in, the private key decrypted in memory only.</summary>
public sealed record DocuSignSettings(string Environment, Guid IntegrationKey, Guid UserId, Guid AccountId, string PrivateKeyPem, TimeSpan Timeout)
{
    /// <summary>The sign-in host the environment fixes: never typed by anyone.</summary>
    public string AuthHost => SignatureRules.AuthHost(Environment);

    /// <summary>The key is never printed (a record's ToString would otherwise list it).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Environment = {Environment}, PrivateKeyPem = [redacted]");
        return true;
    }
}

/// <summary>The result of signing in and reading the account: a code on failure, the account's name on success.</summary>
public sealed record SignatureProbeResult(bool Ok, string? Code, string? Message, string? AccountName)
{
    public static SignatureProbeResult Success(string? accountName) => new(true, null, null, accountName);

    public static SignatureProbeResult Failure(string code) => new(false, code, SignatureMessages.For(code), null);
}

/// <summary>One signer of an envelope, built from the run data. Never stored or logged.</summary>
public sealed record EnvelopeSigner(string Name, string Email, int RoutingOrder);

/// <summary>
/// One envelope to send: the document, the signers, the email DocuSign sends, the expiry in days, the optional anchor text (with <c>{n}</c> for the
/// signer's number) and the request key Verso puts in the hidden custom field <c>verso-request</c>.
/// </summary>
public sealed record EnvelopeDraft(
    string Subject, string? Message, string DocumentName, string DocumentExtension, byte[] Content, IReadOnlyList<EnvelopeSigner> Signers, int ExpireDays,
    string? Anchor, string RequestKey)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Content = [{Content.Length} bytes], Signers = [{Signers.Count}], ExpireDays = {ExpireDays}, RequestKey = {RequestKey}");
        return true;
    }
}

/// <summary>
/// The outcome of sending one envelope. <see cref="Message"/> is Verso's wording for <see cref="Code"/>, never DocuSign's. <see cref="Rejected"/>: DocuSign
/// refused the envelope as invalid (400), nothing created, <see cref="ErrorCode"/> is its error constant. <see cref="OutcomeUnknown"/>: the envelope may exist.
/// </summary>
public sealed record SignatureSendResult(string? Code, string? Message, string? EnvelopeId, bool OutcomeUnknown, bool Rejected, string? ErrorCode, int? HttpStatus, long DurationMs)
{
    public bool Ok => Code is null;

    public static SignatureSendResult Success(string envelopeId, int status, long durationMs) => new(null, null, envelopeId, false, false, null, status, durationMs);

    /// <summary>Nothing was sent, or DocuSign refused it for a reason that is not the data's.</summary>
    public static SignatureSendResult NotSent(string code, int? status = null, long durationMs = 0) => new(code, SignatureMessages.For(code), null, false, false, null, status, durationMs);

    /// <summary>DocuSign refused the envelope as invalid: nothing created.</summary>
    public static SignatureSendResult Refused(string? errorCode, int status, long durationMs) =>
        new("signature.rejected", SignatureMessages.For("signature.rejected"), null, false, true, errorCode, status, durationMs);

    /// <summary>The request may have been received: the envelope may exist.</summary>
    public static SignatureSendResult Unknown(int? status = null, long durationMs = 0) =>
        new("signature.outcome_unknown", SignatureMessages.OutcomeUnknown, null, true, false, null, status, durationMs);
}

/// <summary>An envelope's status as DocuSign reports it (lower case), or a code when it could not be read.</summary>
public sealed record SignatureStatusResult(string? Code, string? Status)
{
    public bool Ok => Code is null;

    public static SignatureStatusResult Of(string status) => new(null, status);

    public static SignatureStatusResult Failure(string code) => new(code, null);
}

/// <summary>The combined signed PDF, or a code when it could not be read.</summary>
public sealed record SignatureDownloadResult(string? Code, byte[]? Content)
{
    public bool Ok => Code is null;

    public static SignatureDownloadResult Of(byte[] content) => new(null, content);

    public static SignatureDownloadResult Failure(string code) => new(code, null);
}

/// <summary>
/// Talks to DocuSign (Infrastructure, Worker only). It does NOT check the connection's switch or whether it is active: only <see cref="SignatureService"/>
/// and <see cref="SignatureConnectionTestRunner"/> call it. Every call signs in first (JWT grant; the token is cached in memory) and uses only the account's
/// <c>https://*.docusign.net</c> address. Failures are results with a code, never exceptions (except cancellation).
/// </summary>
public interface IDocuSignClient
{
    /// <summary>Signs in and reads the user's accounts: the connection's account must be one of them. Nothing is sent.</summary>
    Task<SignatureProbeResult> ProbeAsync(DocuSignSettings settings, CancellationToken ct);

    /// <summary>Creates and sends ONE envelope (status <c>sent</c>). Never retried.</summary>
    Task<SignatureSendResult> SendAsync(DocuSignSettings settings, EnvelopeDraft draft, CancellationToken ct);

    /// <summary>Reads an envelope's status.</summary>
    Task<SignatureStatusResult> StatusAsync(DocuSignSettings settings, string envelopeId, CancellationToken ct);

    /// <summary>Downloads the combined signed PDF of a completed envelope, at most <paramref name="maxBytes"/>.</summary>
    Task<SignatureDownloadResult> DownloadAsync(DocuSignSettings settings, string envelopeId, int maxBytes, CancellationToken ct);
}

/// <summary>Worker side of the Request e-signature step: checks the connection, decrypts the key and sends one envelope.</summary>
public interface ISignatureSend
{
    Task<SignatureSendResult> RunAsync(string connectionKey, EnvelopeDraft draft, CancellationToken ct);
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface ISignatureConnectionTestJobs
{
    void Enqueue(Guid testId);
}

/// <summary>The Worker's polling of sent envelopes (section <c>ESignature</c>).</summary>
public sealed class SignaturePollingOptions
{
    public const string Section = "ESignature";

    /// <summary>DocuSign's rule: an envelope's status is asked for at most once every 15 minutes. A shorter setting is raised to this.</summary>
    public static readonly TimeSpan MinPollInterval = TimeSpan.FromMinutes(15);

    /// <summary>How long after the due time failing checks go on before the run continues as <c>unchecked</c>.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(7);

    /// <summary>How long resolved requests are kept.</summary>
    public static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(7);

    /// <summary>The first check of a new envelope: soon, so a document signed at once moves on quickly (still within DocuSign's rule).</summary>
    public static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(15);

    /// <summary>The largest signed PDF the Worker downloads (DocuSign's own document limit).</summary>
    public const int MaxDocumentBytes = 25 * 1024 * 1024;

    /// <summary>The most requests one pass checks; the next pass takes the rest.</summary>
    public const int Batch = 20;

    private TimeSpan _pollInterval = MinPollInterval;

    public TimeSpan PollInterval
    {
        get => _pollInterval;
        set => _pollInterval = value < MinPollInterval ? MinPollInterval : value;
    }
}

/// <summary>Verso's own wording for each code. DocuSign's messages can name people or addresses, so they are never passed on.</summary>
public static class SignatureMessages
{
    public const string OutcomeUnknown =
        "The outcome is unknown: the envelope may or may not have been sent. Search DocuSign for an envelope whose custom field verso-request has the request key in the step result before running this step again.";

    public static string For(string code) => code switch
    {
        "signature.connection_unavailable" => "The e-signature connection no longer exists or is switched off.",
        "signature.sending_not_allowed" => "An administrator has not allowed workflows to send for signature through this connection (Configuration, Connections).",
        "signature.secret_unreadable" => "The stored private key can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "signature.key_invalid" => "The stored private key is not a usable RSA key in PEM form.",
        "signature.consent_required" => "The DocuSign user has not granted this app consent yet. Grant it once (see the runbook), then try again.",
        "signature.login_failed" => "DocuSign refused the sign-in: check the integration key, the user id, the private key and the environment.",
        "signature.account_not_found" => "The DocuSign user has no access to this account id, or the account's address is not a DocuSign address Verso uses.",
        "signature.unauthorized" => "DocuSign refused the request: the user may not send from this account.",
        "signature.rate_limited" => "DocuSign asked Verso to slow down (too many requests).",
        "signature.unreachable" => "DocuSign could not be reached. Check the network or firewall.",
        "signature.certificate_untrusted" => "DocuSign's certificate could not be verified.",
        "signature.timeout" => "DocuSign did not answer in time.",
        "signature.bad_answer" => "DocuSign's answer was not understood.",
        "signature.rejected" => "DocuSign refused the envelope as invalid (for example a signer's address, or the signature text is not in the document). Nothing was sent.",
        "signature.not_found" => "DocuSign does not know this envelope.",
        "signature.document_too_large" => "The signed document is larger than Verso downloads (25 MB).",
        "signature.server_error" => "DocuSign answered with an error.",
        "signature.outcome_unknown" => OutcomeUnknown,
        _ => "DocuSign could not be used.",
    };
}

public static class SignatureContexts
{
    public static string PrivateKey(string key) => $"signature-connection:{key}";
}

/// <summary>The rules of e-signature connection settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class SignatureRules
{
    public const string KeyPattern = "^[a-z0-9][a-z0-9-]{1,63}$";
    public const int MaxPrivateKeyLength = 16 * 1024;
    public const int DefaultTimeoutSeconds = 30;

    public static readonly IReadOnlyList<string> Environments = [Domain.Connections.SignatureConnection.Demo, Domain.Connections.SignatureConnection.Production];

    public static bool IsValidKey(string? key) => key is not null && KeyRegex().IsMatch(key);

    /// <summary>The sign-in host of an environment: DocuSign's developer sandbox or production.</summary>
    public static string AuthHost(string environment) =>
        environment == Domain.Connections.SignatureConnection.Production ? "account.docusign.com" : "account-d.docusign.com";

    /// <summary>An RSA private key in PEM form (it is parsed only in the Worker).</summary>
    public static bool LooksLikePrivateKey(string text) =>
        text.Contains("-----BEGIN ", StringComparison.Ordinal) && text.Contains("PRIVATE KEY-----", StringComparison.Ordinal);

    /// <summary>The account's API address from <c>userinfo</c>: only <c>https://</c> on a host ending in <c>.docusign.net</c>, no path, user or port.</summary>
    public static Uri? AcceptableBaseUri(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath.Trim('/').Length > 0
            || !uri.Host.EndsWith(".docusign.net", StringComparison.OrdinalIgnoreCase) || !HostRegex().IsMatch(uri.Host))
        {
            return null;
        }

        return new Uri($"https://{uri.Host.ToLowerInvariant()}/");
    }

    /// <summary>An envelope id as DocuSign gives it (a GUID).</summary>
    public static bool IsValidEnvelopeId(string? id) => Guid.TryParse(id, out _) && id!.Length <= Domain.Ingestion.SignatureRequest.MaxEnvelopeIdLength;

    [GeneratedRegex(KeyPattern, RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostRegex();
}
