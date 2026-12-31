using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Verso.Application.Mailboxes;
using Verso.Application.Sftp;
using Verso.Application.Uploads;

namespace Verso.Application.SharePoint;

/// <summary>
/// Creates or updates a SharePoint connection (ADR 0097). <see cref="Key"/> is used on create only. <see cref="ClientSecret"/>: null keeps the stored one,
/// a value replaces it; <see cref="ClearClientSecret"/> removes it. It is never returned.
/// </summary>
public sealed record SaveSharePointConnectionRequest(
    string? Key, string? Name, string? TenantId, string? ClientId, IReadOnlyList<string>? Sites, int? TimeoutSeconds,
    string? ClientSecret, bool? ClearClientSecret, bool? AllowReading);

/// <summary>A SharePoint connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record SharePointConnectionDto(
    Guid Id, string Key, string Name, string TenantId, string ClientId, IReadOnlyList<string> Sites, int TimeoutSeconds,
    bool IsActive, bool HasClientSecret, bool AllowReading, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the SharePoint connection dropdown of a step: key, name, the reading switch and the sites to choose from. Nothing else.</summary>
public sealed record SharePointConnectionOptionDto(string Key, string Name, bool AllowsReading, IReadOnlyList<string> Sites);

/// <summary>What Test connection found at one allowed site: its name and how many libraries and lists it has, or why it could not be read.</summary>
public sealed record SharePointSiteResultDto(string Site, bool Ok, string? Code, string? Message, string? Name, int? Libraries, int? Lists);

/// <summary>The state of a connection test: never the client id or the secret.</summary>
public sealed record SharePointConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, IReadOnlyList<SharePointSiteResultDto> Sites,
    DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What the client needs to sign in, the client secret decrypted in memory only.</summary>
public sealed record SharePointSettings(string TenantId, string ClientId, string ClientSecret, TimeSpan Timeout)
{
    /// <summary>The secret is never printed (a record's ToString would otherwise list it).</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"TenantId = {TenantId}, ClientSecret = [redacted]");
        return true;
    }
}

/// <summary>One file of a folder. <see cref="Version"/> changes when the content does.</summary>
public sealed record SharePointFile(string DriveId, string Id, string Name, long Size, string Version, DateTimeOffset Modified, bool Malware);

/// <summary>A SharePoint call that failed, with Verso's code (<see cref="SharePointMessages"/>). <see cref="RetryAfter"/>: how long SharePoint asked Verso to wait.</summary>
public sealed class SharePointException(string code, TimeSpan? retryAfter = null) : Exception(code)
{
    public string Code { get; } = code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Reads SharePoint Online through Microsoft Graph with GET requests only (Worker only). It does NOT check the connection's switch or its site list: only
/// <see cref="SharePointConnectionTestRunner"/>, <see cref="SharePointFolderPolling"/>, <see cref="SharePointListPolling"/>, <see cref="SharePointFileFetch"/> and <see cref="SharePointLookup"/> call it. Failures are <see cref="SharePointException"/>.
/// </summary>
public interface ISharePointClient
{
    /// <summary>Signs in once; the token stays in memory for the session.</summary>
    Task<ISharePointSession> OpenAsync(SharePointSettings settings, CancellationToken ct);
}

public interface ISharePointSession : IAsyncDisposable
{
    /// <summary>Reads the site's name and counts its libraries and lists. No file or item is read.</summary>
    Task<(string Name, int Libraries, int Lists)> DescribeSiteAsync(string site, CancellationToken ct);

    /// <summary>
    /// Every file directly in the folder (empty: the top of the library), read page by page. More than <paramref name="maxEntries"/> files and folders is
    /// <c>sharepoint.folder_too_large</c>, never a part of the list.
    /// </summary>
    Task<IReadOnlyList<SharePointFile>> ListFolderAsync(string site, string library, string folder, int maxEntries, CancellationToken ct);

    /// <summary>The file at this path inside the library, or null when there is none (or the path is a folder).</summary>
    Task<SharePointFile?> FindFileAsync(string site, string library, string path, CancellationToken ct);

    /// <summary>The file's bytes, or null when it is larger than <paramref name="maxBytes"/>. A file that is gone is <c>sharepoint.file_not_found</c>.</summary>
    Task<byte[]?> ReadAsync(SharePointFile file, long maxBytes, CancellationToken ct);

    /// <summary>The list with this name (as SharePoint shows it, ignoring capitals).</summary>
    Task<SharePointListRef> FindListAsync(string site, string list, CancellationToken ct);

    /// <summary>
    /// Every item that meets all the conditions, without values and without folders, read page by page. More than <paramref name="maxItems"/> is
    /// <c>sharepoint.list_too_large</c>, never a part of the list.
    /// </summary>
    Task<IReadOnlyList<SharePointListEntry>> ListItemsAsync(SharePointListRef list, IReadOnlyList<SharePointCondition> conditions, int maxItems, CancellationToken ct);

    /// <summary>
    /// The item's values in these columns, an empty one as null; null when the item is gone. A column the list doesn't have is
    /// <c>sharepoint.column_not_found</c>.
    /// </summary>
    Task<JsonObject?> ReadItemAsync(SharePointListRef list, string itemId, IReadOnlyList<string> columns, CancellationToken ct);

    /// <summary>The values of the items a filter written by <see cref="SharePointListRules.Filter"/> matches: it stops looking after the second.</summary>
    Task<IReadOnlyList<JsonObject>> FindItemsAsync(SharePointListRef list, string filter, IReadOnlyList<string> columns, CancellationToken ct);
}

/// <summary>Verso's own wording for each code. Microsoft's messages can name sites, files or people, so they are never passed on.</summary>
public static class SharePointMessages
{
    public static string For(string code) => code switch
    {
        "sharepoint.connection_unavailable" => "The SharePoint connection no longer exists or is switched off.",
        "sharepoint.reading_not_allowed" => "An administrator has not allowed workflows to read through this connection (Configuration, Connections).",
        "sharepoint.site_not_allowed" => "This site is not in the connection's list of sites.",
        "sharepoint.secret_unreadable" => "The stored client secret can't be read: there is none, or the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "sharepoint.login_failed" => "Microsoft refused the sign-in. Check the tenant id, the client id and the client secret, and whether the secret has expired.",
        "sharepoint.access_denied" => "The application may not read this. Grant it the Sites.Selected permission with the read role on the site.",
        "sharepoint.site_not_found" => "The site was not found, or the application may not see it.",
        "sharepoint.library_not_found" => "The site has no document library with this name.",
        "sharepoint.folder_not_found" => "The library has no folder with this path.",
        "sharepoint.folder_too_large" => "The folder holds too many files and folders to check. Use a smaller folder.",
        "sharepoint.file_not_found" => "The file is no longer there.",
        "sharepoint.list_not_found" => "The site has no list with this name.",
        "sharepoint.list_too_large" => "Too many items match the filter to check. Narrow the filter.",
        "sharepoint.column_not_found" => "The list has no column with one of the names given. Use the internal names, which can differ from the ones SharePoint shows.",
        "sharepoint.query_refused" => "SharePoint refused the request for list items. A column in the filter may not exist, may hold another kind of value, or may have no index: SharePoint can refuse to filter on a column without one.",
        "sharepoint.answer_mismatch" => "SharePoint returned an item that doesn't have the key asked for, so Verso did not use it. Match on a plain text or number column.",
        "sharepoint.bad_settings" => "The step's settings can't be used.",
        "sharepoint.redirect_refused" => "SharePoint sent the download to an address Verso does not follow.",
        "sharepoint.throttled" => "SharePoint asked Verso to wait before asking again.",
        "sharepoint.timeout" => "Microsoft did not answer in time.",
        "sharepoint.unreachable" => "Microsoft Graph could not be reached. Check the Worker's network, proxy and firewall.",
        "sharepoint.unavailable" => "Microsoft Graph answered with an error.",
        "sharepoint.protocol_error" => "Microsoft's answer was not understood.",
        "sharepoint.workflow_unavailable" => "The workflow is switched off or has no published version.",
        "sharepoint.run_not_started" => "A run could not be started for a file or list item.",
        "sharepoint.test_not_queued" => "The test could not be queued. Is the job storage reachable?",
        "sharepoint.test_failed" => "The test could not be run.",
        "sharepoint.sites_failed" => "The sign-in worked, but not every site could be read.",
        _ => "SharePoint could not be used.",
    };
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface ISharePointConnectionTestJobs
{
    void Enqueue(Guid testId);
}

public static class SharePointConnectionContexts
{
    public static string ClientSecret(string key) => $"sharepoint-connection:{key}";
}

/// <summary>The rules of SharePoint connection and step settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class SharePointRules
{
    public const string KeyPattern = SftpRules.KeyPattern;
    public const int MaxSites = 20;
    public const int MaxSiteLength = 300;
    public const int MaxSecretLength = 1024;
    public const int MaxFolderLength = 400;
    public const int MaxNameLength = 255;

    /// <summary>Characters SharePoint doesn't allow in names, and control characters.</summary>
    private const string NotInNames = "\"*:<>?/\\|";

    public static bool IsValidKey(string? key) => SftpRules.IsValidKey(key);

    public static bool IsValidId(string? id) => MailboxProviders.IsValidGuid(id);

    /// <summary>
    /// A site address as it is stored: <c>https://name.sharepoint.com</c> or that with <c>/sites/…</c> or <c>/teams/…</c>, the host in lower case and no
    /// trailing slash. Null when it is anything else (another host, a port, a user, a query, OneDrive).
    /// </summary>
    public static string? NormaliseSite(string? address)
    {
        var text = (address ?? "").Trim().TrimEnd('/');
        if (text.Length > MaxSiteLength || SiteRegex().Match(text) is not { Success: true } match)
        {
            return null;
        }

        var tenant = match.Groups["tenant"].Value.ToLowerInvariant();
        var path = match.Groups["path"].Value;
        return tenant.EndsWith("-my", StringComparison.Ordinal) || path.Split('/').Any(p => p is "." or "..") ? null : $"https://{tenant}.sharepoint.com{path}";
    }

    /// <summary>A library's name: not empty and without characters SharePoint refuses.</summary>
    public static bool IsValidLibrary(string name) => name.Length is > 0 and <= MaxNameLength && IsName(name);

    /// <summary>A folder path inside the library without a leading slash; empty is the top. No empty, <c>.</c> or <c>..</c> parts.</summary>
    public static bool IsValidFolder(string folder) => folder.Length == 0 || (folder.Length <= MaxFolderLength && folder.Split('/').All(IsName));

    /// <summary>A path to a file inside the library: folders and a name, none empty, <c>.</c> or <c>..</c>.</summary>
    public static bool IsValidPath(string path) => path.Length > 0 && IsValidFolder(path);

    /// <summary>The problems of the site, library and accepted types a step reads from, as (setting, message). Empty ones are the schema's to report.</summary>
    internal static IEnumerable<(string Field, string Message)> SourceProblems(string site, string library, string accept)
    {
        if (site.Length > 0 && NormaliseSite(site) is null)
        {
            yield return ("site", "Choose one of the connection's sites, such as https://bank.sharepoint.com/sites/Loans.");
        }

        if (library.Length > 0 && !IsValidLibrary(library))
        {
            yield return ("library", "Enter the library's name as SharePoint shows it, such as Documents: a name, not a path or an address.");
        }

        if (accept.Length > 0)
        {
            var types = UploadRules.ParseAccept(accept);
            if (UploadRules.ValidateAccept(accept) is { } problem)
            {
                yield return ("accept", problem);
            }
            else if (UploadRules.InsideZip(types).Count != types.Count)
            {
                yield return ("accept", "ZIP, 7Z and RAR files can't be read from SharePoint. List the other types only.");
            }
        }
    }

    /// <summary>A file name pattern with <c>*</c> and <c>?</c>.</summary>
    public static bool IsValidPattern(string pattern) =>
        pattern.Length <= 100 && !pattern.Any(c => char.IsControl(c) || (NotInNames.Contains(c, StringComparison.Ordinal) && c is not ('*' or '?')));

    private static bool IsName(string name) =>
        name.Trim().Length > 0 && name is not ("." or "..") && IsNameText(name);

    /// <summary>Whether the text holds only characters SharePoint allows in names (a slash is not one).</summary>
    internal static bool IsNameText(string text) => !text.Any(c => char.IsControl(c) || NotInNames.Contains(c, StringComparison.Ordinal));

    [GeneratedRegex(@"^https://(?<tenant>[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)\.sharepoint\.com(?<path>(?:/(?:sites|teams)(?:/[A-Za-z0-9._~-]+)+)?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SiteRegex();
}
