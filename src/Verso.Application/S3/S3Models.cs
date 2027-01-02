using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Verso.Application.AzureBlob;
using Verso.Application.CloudFiles;
using Verso.Application.Connections;
using Verso.Application.Sftp;
using Verso.Application.Uploads;

namespace Verso.Application.S3;

/// <summary>
/// Creates or updates an Amazon S3 connection (ADR 0099). <see cref="Key"/> is used on create only. <see cref="SecretAccessKey"/>: null keeps the stored one,
/// a value replaces it; <see cref="ClearSecretAccessKey"/> removes it. It is never returned.
/// </summary>
public sealed record SaveS3ConnectionRequest(
    string? Key, string? Name, string? AccessKeyId, string? Region, IReadOnlyList<string>? Buckets, int? TimeoutSeconds,
    string? SecretAccessKey, bool? ClearSecretAccessKey, bool? AllowReading);

/// <summary>An Amazon S3 connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record S3ConnectionDto(
    Guid Id, string Key, string Name, string AccessKeyId, string Region, IReadOnlyList<string> Buckets, int TimeoutSeconds,
    bool IsActive, bool HasSecretAccessKey, bool AllowReading, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One choice in the Amazon S3 connection dropdown of a step: key, name, the reading switch and the buckets to choose from. Nothing else.</summary>
public sealed record S3ConnectionOptionDto(string Key, string Name, bool AllowsReading, IReadOnlyList<string> Buckets);

/// <summary>Whether Test connection could list one allowed bucket, or why not.</summary>
public sealed record S3BucketResultDto(string Bucket, bool Ok, string? Code, string? Message);

/// <summary>The state of a connection test: never the access key.</summary>
public sealed record S3ConnectionTestDto(
    Guid Id, string ConnectionKey, string Status, string? Code, string? Message, IReadOnlyList<S3BucketResultDto> Buckets,
    DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

/// <summary>What the client needs to sign its requests, the secret access key decrypted in memory only.</summary>
public sealed record S3Settings(string AccessKeyId, string SecretAccessKey, string Region, TimeSpan Timeout)
{
    /// <summary>The secret is never printed (a record's ToString would otherwise list it).</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Region = {Region}, SecretAccessKey = [redacted]");
        return true;
    }
}

/// <summary>One file of a bucket. <see cref="CloudFile.Version"/> comes from the ETag, which changes with the content but not with the metadata.</summary>
public sealed record S3File(string Name, long Size, string ETag, string Version, DateTimeOffset Modified, bool Archived = false)
    : CloudFile(Name, Size, ETag, Version, Modified, Archived);

/// <summary>An S3 call that failed, with Verso's code (<see cref="S3Messages"/>).</summary>
public sealed class S3Exception(string code, TimeSpan? retryAfter = null) : CloudStorageException(code, retryAfter);

/// <summary>
/// Reads Amazon S3 with GET requests only (Worker only). There is no sign-in: every request is signed. It does NOT check the connection's switch or its list
/// of buckets: only <see cref="S3ConnectionTestRunner"/>, <see cref="S3FolderPolling"/> and <see cref="S3FileFetch"/> call it. Failures are <see cref="S3Exception"/>.
/// </summary>
public interface IS3Client
{
    /// <summary>Asks for a listing of one entry, to see whether the bucket can be listed. No file is read.</summary>
    Task ProbeBucketAsync(S3Settings settings, string bucket, CancellationToken ct);

    /// <summary>
    /// Every file in the folder (empty: the top of the bucket), with <paramref name="subfolders"/> also those further down, read page by page. More than
    /// <paramref name="maxEntries"/> files and folders is <c>s3.folder_too_large</c>, never a part of the list.
    /// </summary>
    Task<IReadOnlyList<S3File>> ListAsync(S3Settings settings, string bucket, string folder, bool subfolders, int maxEntries, CancellationToken ct);

    /// <summary>
    /// The file with exactly this whole name, or null when there is none. Asked through the listing: a download answers "access denied", not "not found", to a
    /// login that may not list.
    /// </summary>
    Task<S3File?> FindAsync(S3Settings settings, string bucket, string name, CancellationToken ct);

    /// <summary>
    /// The bytes of exactly the version that was listed, or null when they are more than <paramref name="maxBytes"/>. A file that is gone is
    /// <c>s3.file_not_found</c>, one that has changed since <c>s3.file_changed</c>.
    /// </summary>
    Task<byte[]?> ReadAsync(S3Settings settings, string bucket, S3File file, long maxBytes, CancellationToken ct);
}

/// <summary>Verso's own wording for each code. S3's messages can name buckets, files or keys, so they are never passed on.</summary>
public static class S3Messages
{
    public static string For(string code) => code switch
    {
        "s3.connection_unavailable" => "The Amazon S3 connection no longer exists or is switched off.",
        "s3.reading_not_allowed" => "An administrator has not allowed workflows to read through this connection (Configuration, Connections).",
        "s3.bucket_not_allowed" => "This bucket is not in the connection's list of buckets.",
        "s3.secret_unreadable" => "The stored secret access key can't be read: there is none, or the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "s3.login_failed" => "AWS refused the access key. Check the access key id and the secret access key, and whether the key is still active.",
        "s3.clock_wrong" => "AWS refused the request because the Worker server's clock is wrong. Correct the time on that server.",
        "s3.wrong_region" => "The bucket is not in this connection's region. Check the region; a bucket in another region needs its own connection.",
        "s3.access_denied" => "AWS refused access. Give the IAM user s3:ListBucket on the bucket and s3:GetObject on its files. A bucket policy or an encryption key (KMS) can also refuse single files.",
        "s3.bucket_not_found" => "There is no bucket with this name.",
        "s3.folder_too_large" => "The folder holds too many files to check. Use a smaller folder, or let an S3 lifecycle rule remove old files.",
        "s3.file_not_found" => "The file is no longer there.",
        "s3.file_changed" => "The file changed while it was being read.",
        "s3.file_unreadable" => "AWS did not accept the request for this file.",
        "s3.content_mismatch" => "The file that arrived doesn't match the size or checksum AWS gave for it.",
        "s3.archived" => "The file is archived and can't be read until someone restores it.",
        "s3.throttled" => "AWS asked Verso to wait before asking again.",
        "s3.timeout" => "AWS did not answer in time.",
        "s3.unreachable" => "Amazon S3 could not be reached. Check the Worker's network, proxy and firewall.",
        "s3.unavailable" => "AWS answered with an error.",
        "s3.protocol_error" => "AWS's answer was not understood.",
        "s3.workflow_unavailable" => "The workflow is switched off or has no published version.",
        "s3.run_not_started" => "A run could not be started for a file.",
        "s3.test_not_queued" => "The test could not be queued. Is the job storage reachable?",
        "s3.test_failed" => "The test could not be run.",
        "s3.buckets_failed" => "Not every bucket could be read.",
        _ => "Amazon S3 could not be used.",
    };
}

/// <summary>Queues the Worker job that runs a connection test (Hangfire in Infrastructure).</summary>
public interface IS3ConnectionTestJobs
{
    void Enqueue(Guid testId);
}

public static class S3ConnectionContexts
{
    public static string SecretAccessKey(string key) => $"s3-connection:{key}";
}

/// <summary>The rules of Amazon S3 connection and step settings, shared by the API's validation and the Worker's checks.</summary>
public static partial class S3Rules
{
    public const string KeyPattern = SftpRules.KeyPattern;
    public const int MaxBuckets = 20;
    public const int MaxBucketLength = 63;
    public const int MaxSecretLength = 1024;
    public const int MaxFolderLength = AzureBlobRules.MaxFolderLength;

    public static bool IsValidKey(string? key) => SftpRules.IsValidKey(key);

    public static bool IsValidRegion(string region) => AiProviders.IsAwsRegion(region);

    /// <summary>
    /// The name of an ordinary bucket without dots: Verso puts it in the host name, where AWS's certificate covers no dots (ADR 0099, point 2). The endings are
    /// those AWS keeps for access points, directory buckets and table buckets.
    /// </summary>
    public static bool IsValidBucket(string? bucket) => bucket is not null && BucketRegex().IsMatch(bucket);

    public static bool IsValidFolder(string folder) => AzureBlobRules.IsValidFolder(folder);

    /// <summary>A path to a file inside the bucket: folders and a name, none empty, <c>.</c> or <c>..</c>.</summary>
    public static bool IsValidPath(string path) => AzureBlobRules.IsValidPath(path);

    public static bool IsValidPattern(string pattern) => AzureBlobRules.IsValidPattern(pattern);

    /// <summary>Whether a name can be put in an address and still mean the same file.</summary>
    public static bool IsAddressable(string name) => AzureBlobRules.IsAddressable(name);

    /// <summary>The problems of the bucket and accepted types a step reads, as (setting, message). Empty ones are the schema's to report.</summary>
    internal static IEnumerable<(string Field, string Message)> SourceProblems(string bucket, string accept)
    {
        if (bucket.Length > 0 && !IsValidBucket(bucket))
        {
            yield return ("bucket", "Choose one of the connection's buckets.");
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
                yield return ("accept", "ZIP, 7Z and RAR files can't be read from Amazon S3. List the other types only.");
            }
        }
    }

    [GeneratedRegex(@"\A(?!xn--|sthree-)(?!.*(?:-s3alias|--ol-s3|--x-s3|--table-s3)\z)[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex BucketRegex();
}
