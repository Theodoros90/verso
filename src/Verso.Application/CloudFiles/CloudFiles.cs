using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Sftp;
using Verso.Application.Uploads;

namespace Verso.Application.CloudFiles;

/// <summary>
/// One file in cloud storage (ADR 0098, ADR 0099). <see cref="Name"/> is its whole name with the folders, which is also its identity. <see cref="ETag"/> marks
/// exactly the version that was listed; <see cref="Version"/> changes when the content does. <see cref="Archived"/>: it can't be read until someone brings it back.
/// </summary>
public abstract record CloudFile(string Name, long Size, string ETag, string Version, DateTimeOffset Modified, bool Archived)
{
    /// <summary>The last part of the name.</summary>
    public string FileName => Name[(Name.LastIndexOf('/') + 1)..];

    /// <summary>The folder part of the name, without a trailing slash; empty at the top.</summary>
    public string Folder => Name.LastIndexOf('/') is var at and > 0 ? Name[..at] : "";
}

/// <summary>A call to a cloud storage service that failed, with Verso's code. <see cref="RetryAfter"/>: how long the service asked Verso to wait.</summary>
public abstract class CloudStorageException(string code, TimeSpan? retryAfter) : Exception(code)
{
    public string Code { get; } = code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>What the inputs that watch a cloud folder have in common. <see cref="Container"/> is the container or bucket.</summary>
public abstract record CloudFolderSettings(
    string Connection, string Container, string Folder, bool Subfolders, string Pattern, string Accept, string MaxSize, TimeSpan Interval, bool RunExisting, bool RunChanged)
{
    /// <summary>The shortest custom check interval: every check reads the whole folder.</summary>
    public const int MinCustomPollMs = 60_000;

    public const string ExistingRun = "run";
    public const string ChangedRunAgain = "run-again";

    /// <summary>The design-time problems of the step, as (setting, message); none when it can poll. Empty required settings are the schema's to report.</summary>
    public abstract IEnumerable<(string Field, string Message)> Problems();

    /// <summary>Whether the Worker can poll with these settings: nothing missing and no problem.</summary>
    public bool CanPoll => Connection.Length > 0 && Container.Length > 0 && Accept.Length > 0 && !Problems().Any();

    public IReadOnlyList<UploadType> Types => UploadRules.ParseAccept(Accept);

    /// <summary>Whether a file name matches the step's pattern (case-insensitive; no pattern matches every file).</summary>
    public bool Matches(string fileName) =>
        Pattern.Length == 0 || Regex.IsMatch(fileName, "^" + Regex.Escape(Pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));

    /// <summary>A fingerprint of what is read in this account. Capitals count, as they do in the storage.</summary>
    public string SourceKey(string account) => CloudFileKeys.Hash(account, Container, Folder, Subfolders ? "subfolders" : "");

    protected static TimeSpan IntervalOf(JsonElement config)
    {
        var poll = SftpInputSettings.IntervalOf(Text(config, "poll"), Integer(config, "pollMs"));
        return poll < TimeSpan.FromMilliseconds(MinCustomPollMs) ? TimeSpan.FromMilliseconds(MinCustomPollMs) : poll;
    }

    protected static bool Flag(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    protected static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static int? Integer(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}

/// <summary>The Worker's settings of such an input.</summary>
public abstract class CloudInputOptions
{
    /// <summary>Files read per folder per check; the rest wait for the next check.</summary>
    public int MaxFilesPerPoll { get; set; } = 25;

    /// <summary>The most files and folders a watched folder may hold; a larger one fails the check instead of missing files.</summary>
    public int MaxEntries { get; set; } = 20_000;

    /// <summary>A file changed more recently than this may still be being written.</summary>
    public TimeSpan MinFileAge { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a Worker holds a folder it is checking; after that another Worker may check it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(10);
}

internal static class CloudFileKeys
{
    /// <summary>A file has no id of its own: its whole name is its identity, capitals included.</summary>
    public static string Item(string account, string container, CloudFile file) => Hash(account, container, file.Name);

    public static string Version(CloudFile file) => Hash(file.Version);

    public static string Hash(params string[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
}
