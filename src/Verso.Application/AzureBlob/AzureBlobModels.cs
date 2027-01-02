using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Verso.Application.CloudFiles;
using Verso.Application.Mailboxes;
using Verso.Application.Sftp;
using Verso.Application.Uploads;

namespace Verso.Application.AzureBlob;

/// <summary>
/// Creates or updates an Azure Blob connection (ADR 0098). <see cref="Key"/> is used on create only. <see cref="ClientSecret"/>: null keeps the stored one,
/// a value replaces it; <see cref="ClearClientSecret"/> removes it. It is never returned.
/// </summary>
public sealed record SaveAzureBlobConnectionRequest(
    string? Key, string? Name, string? TenantId, string? ClientId, string? Account, IReadOnlyList<string>? Containers, int? TimeoutSeconds,
    string? ClientSecret, bool? ClearClientSecret, bool? AllowReading);

/// <summary>An Azure Blob connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record AzureBlobConnectionDto(
    Guid Id, string Key, string Name, string TenantId, string ClientId, string Account, IReadOnlyList<string> Containers, int TimeoutSeconds,
    bool IsActive, bool HasClientSecret, bool AllowReading, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the Azure Blob connection dropdown of a step: key, name, the reading switch and the containers to choose from. Nothing else.</summary>
public sealed record AzureBlobConnectionOptionDto(string Key, string Name, bool AllowsReading, IReadOnlyList<string> Containers);

/// <summary>Whether Test connection could list one allowed container, or why not.</summary>
public sealed record AzureBlobContainerResultDto(string Container, bool Ok, string? Code, string? Message);

/// <summary>The state of a connection test: never the client id or the secret.</summary>
public sealed record AzureBlobConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, IReadOnlyList<AzureBlobContainerResultDto> Containers,
    DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What the client needs to sign in, the client secret decrypted in memory only.</summary>
public sealed record AzureBlobSettings(string TenantId, string ClientId, string Account, string ClientSecret, TimeSpan Timeout)
{
    /// <summary>The secret is never printed (a record's ToString would otherwise list it).</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"TenantId = {TenantId}, Account = {Account}, ClientSecret = [redacted]");
        return true;
    }
}

/// <summary>
/// One file of a container. <see cref="CloudFile.Version"/> comes from the MD5 when Azure holds one, else from the ETag.
/// </summary>
public sealed record AzureBlobFile(string Name, long Size, string ETag, string Version, DateTimeOffset Modified, bool IsBlockBlob = true, bool Archived = false)
    : CloudFile(Name, Size, ETag, Version, Modified, Archived);

/// <summary>An Azure call that failed, with Verso's code (<see cref="AzureBlobMessages"/>).</summary>
public sealed class AzureBlobException(string code, TimeSpan? retryAfter = null) : CloudStorageException(code, retryAfter);

/// <summary>
/// Reads Azure Blob Storage with GET requests only (Worker only). It does NOT check the connection's switch or its container list: only
/// <see cref="AzureBlobConnectionTestRunner"/>, <see cref="AzureBlobFolderPolling"/> and <see cref="AzureBlobFileFetch"/> call it. Failures are <see cref="AzureBlobException"/>.
/// </summary>
public interface IAzureBlobClient
{
    /// <summary>Signs in once; the token stays in memory for the session.</summary>
    Task<IAzureBlobSession> OpenAsync(AzureBlobSettings settings, CancellationToken ct);
}

public interface IAzureBlobSession : IAsyncDisposable
{
    /// <summary>Asks for a listing of one entry, to see whether the container can be read. No file is read.</summary>
    Task ProbeContainerAsync(string container, CancellationToken ct);

    /// <summary>
    /// Every file in the folder (empty: the top of the container), with <paramref name="subfolders"/> also those further down, read page by page. More than
    /// <paramref name="maxEntries"/> files and folders is <c>azureblob.folder_too_large</c>, never a part of the list.
    /// </summary>
    Task<IReadOnlyList<AzureBlobFile>> ListAsync(string container, string folder, bool subfolders, int maxEntries, CancellationToken ct);

    /// <summary>The file with exactly this whole name, capitals included; null when there is none (or it is a folder).</summary>
    Task<AzureBlobFile?> FindAsync(string container, string name, CancellationToken ct);

    /// <summary>
    /// The bytes of exactly the version that was listed, or null when they are more than <paramref name="maxBytes"/>. A file that is gone is
    /// <c>azureblob.file_not_found</c>, one that has changed since <c>azureblob.file_changed</c>.
    /// </summary>
    Task<byte[]?> ReadAsync(string container, AzureBlobFile file, long maxBytes, CancellationToken ct);
}

/// <summary>Verso's own wording for each code. Azure's messages can name accounts, containers or files, so they are never passed on.</summary>
public static class AzureBlobMessages
{
    public static string For(string code) => code switch
    {
        "azureblob.connection_unavailable" => "The Azure Blob connection no longer exists or is switched off.",
        "azureblob.reading_not_allowed" => "An administrator has not allowed workflows to read through this connection (Configuration, Connections).",
        "azureblob.container_not_allowed" => "This container is not in the connection's list of containers.",
        "azureblob.secret_unreadable" => "The stored client secret can't be read: there is none, or the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "azureblob.login_failed" => "Microsoft refused the sign-in. Check the tenant id, the client id and the client secret, and whether the secret has expired.",
        "azureblob.access_denied" => "Azure refused access. Give the application the role Storage Blob Data Reader on the container, and check that the storage account's firewall lets the Worker in.",
        "azureblob.container_not_found" => "The storage account has no container with this name.",
        "azureblob.folder_too_large" => "The folder holds too many files to check. Use a smaller folder, or let an Azure lifecycle rule remove old files.",
        "azureblob.file_not_found" => "The file is no longer there.",
        "azureblob.file_changed" => "The file changed while it was being read.",
        "azureblob.file_unreadable" => "Azure did not accept the request for this file.",
        "azureblob.content_mismatch" => "The file that arrived doesn't match the checksum Azure sent with it.",
        "azureblob.archived" => "The file is in the archive tier and can't be read until someone brings it back online.",
        "azureblob.kind_unsupported" => "The file is an append or page blob. Only ordinary files (block blobs) can be read.",
        "azureblob.redirect_refused" => "Azure sent the request to another address, which Verso does not follow.",
        "azureblob.throttled" => "Azure asked Verso to wait before asking again.",
        "azureblob.timeout" => "Azure did not answer in time.",
        "azureblob.unreachable" => "The storage account could not be reached. Check its name and the Worker's network, proxy and firewall.",
        "azureblob.unavailable" => "Azure answered with an error.",
        "azureblob.protocol_error" => "Azure's answer was not understood.",
        "azureblob.workflow_unavailable" => "The workflow is switched off or has no published version.",
        "azureblob.run_not_started" => "A run could not be started for a file.",
        "azureblob.test_not_queued" => "The test could not be queued. Is the job storage reachable?",
        "azureblob.test_failed" => "The test could not be run.",
        "azureblob.containers_failed" => "The sign-in worked, but not every container could be read.",
        _ => "Azure Blob Storage could not be used.",
    };
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface IAzureBlobConnectionTestJobs
{
    void Enqueue(Guid testId);
}

public static class AzureBlobConnectionContexts
{
    public static string ClientSecret(string key) => $"azure-blob-connection:{key}";
}

/// <summary>The rules of Azure Blob connection and step settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class AzureBlobRules
{
    public const string KeyPattern = SftpRules.KeyPattern;
    public const int MaxContainers = 20;
    public const int MaxContainerLength = 63;
    public const int MaxSecretLength = 1024;
    public const int MaxFolderLength = 400;

    public static bool IsValidKey(string? key) => SftpRules.IsValidKey(key);

    public static bool IsValidId(string? id) => MailboxProviders.IsValidGuid(id);

    /// <summary>A storage account's name. Verso builds the address from it, so nothing else may pass.</summary>
    public static bool IsValidAccount(string? account) => account is not null && AccountRegex().IsMatch(account);

    /// <summary>A container's name: 3 to 63 lower-case letters, digits and single hyphens.</summary>
    public static bool IsValidContainer(string? container) => container is { Length: >= 3 and <= MaxContainerLength } && ContainerRegex().IsMatch(container);

    /// <summary>A folder inside the container without a leading slash; empty is the top. No empty, <c>.</c> or <c>..</c> parts.</summary>
    public static bool IsValidFolder(string folder) => folder.Length == 0 || (folder.Length <= MaxFolderLength && folder.Split('/').All(IsNameText) && IsAddressable(folder));

    /// <summary>A path to a file inside the container: folders and a name, none empty, <c>.</c> or <c>..</c>.</summary>
    public static bool IsValidPath(string path) => path.Length > 0 && IsValidFolder(path);

    /// <summary>Whether the text can be (a piece of) one part of a name.</summary>
    internal static bool IsNameText(string text) => !text.Any(c => char.IsControl(c) || c is '/' or '\\');

    /// <summary>
    /// Whether a name can be put in an address and still mean the same file. Azure allows parts named <c>.</c> and <c>..</c>, but in an address they lead to
    /// another folder, and so possibly to another container.
    /// </summary>
    public static bool IsAddressable(string name) => name.Length > 0 && name.Split('/').All(p => p is not ("" or "." or ".."));

    /// <summary>A file name pattern with <c>*</c> and <c>?</c>.</summary>
    public static bool IsValidPattern(string pattern) => pattern.Length <= 100 && !pattern.Any(c => char.IsControl(c) || c is '/' or '\\');

    /// <summary>The problems of the container and accepted types a step reads, as (setting, message). Empty ones are the schema's to report.</summary>
    internal static IEnumerable<(string Field, string Message)> SourceProblems(string container, string accept)
    {
        if (container.Length > 0 && !IsValidContainer(container))
        {
            yield return ("container", "Choose one of the connection's containers.");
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
                yield return ("accept", "ZIP, 7Z and RAR files can't be read from Azure Blob Storage. List the other types only.");
            }
        }
    }

    [GeneratedRegex(@"\A[a-z0-9]{3,24}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AccountRegex();

    [GeneratedRegex(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerRegex();
}
