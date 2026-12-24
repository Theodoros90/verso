using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Workflows;

namespace Verso.Application.Sftp;

/// <summary>
/// The settings of an SFTP folder input (ADR 0044), read from its config. A step without a connection (every step saved before) stays simulated and
/// gives null.
/// </summary>
public sealed partial record SftpInputSettings(string Connection, string Folder, string Pattern, TimeSpan Interval, string ProcessedFolder, string FailedFolder,
    Ingestion.ZipSettings? Zip = null)
{
    /// <summary>What the step does with a ZIP (ADR 0072); off for every step saved before.</summary>
    public Ingestion.ZipSettings ZipOptions => Zip ?? Ingestion.ZipSettings.Off;

    public const int MaxFolderLength = 300;

    /// <summary>The shortest custom check interval: the polling services look for due checks every 15 seconds.</summary>
    public const int MinCustomPollMs = 15_000;

    /// <summary>
    /// The <c>poll</c> setting as a time span: the Folder input's choices, or <c>custom</c> with <paramref name="pollMs"/> (kept within
    /// <see cref="MinCustomPollMs"/> and a day). 5 minutes for an unknown value or a custom one without milliseconds.
    /// </summary>
    public static TimeSpan IntervalOf(string poll, int? pollMs = null) =>
        poll == Ingestion.FolderPaths.CustomInterval
            ? pollMs is { } ms ? TimeSpan.FromMilliseconds(Math.Clamp(ms, MinCustomPollMs, Ingestion.FolderPaths.MaxCustomIntervalMs)) : TimeSpan.FromMinutes(5)
            : Ingestion.FolderPaths.Intervals.TryGetValue(poll, out var t) ? t : TimeSpan.FromMinutes(5);

    /// <summary>The settings of a step with a connection, or null (no connection: simulated).</summary>
    public static SftpInputSettings? Parse(JsonElement config)
    {
        var connection = Text(config, "connection");
        if (connection.Length == 0)
        {
            return null;
        }

        return new SftpInputSettings(connection, NormaliseFolder(Text(config, "folder")), Text(config, "pattern"), IntervalOf(Text(config, "poll"), Integer(config, "pollMs")),
            NormaliseFolder(Text(config, "processedFolder")), NormaliseFolder(Text(config, "failedFolder")), Ingestion.ZipSettings.Parse(config));
    }

    /// <summary>The design-time problems of a connected step, as (setting, message); none when it can poll.</summary>
    public IEnumerable<(string Field, string Message)> Problems()
    {
        foreach (var (field, label, value) in new[] { ("folder", "The folder", Folder), ("processedFolder", "The processed folder", ProcessedFolder), ("failedFolder", "The failed folder", FailedFolder) })
        {
            if (value.Length == 0)
            {
                yield return (field, $"{label} is required with a connection.");
            }
            else if (!IsValidFolder(value))
            {
                yield return (field, $"{label} must start with / and use letters, digits, spaces and . _ ~ - / only (no . or .. parts).");
            }
        }

        if (ProcessedFolder.Length > 0 && ProcessedFolder == Folder)
        {
            yield return ("processedFolder", "The processed folder must not be the folder that is read: files would be read again.");
        }

        if (FailedFolder.Length > 0 && FailedFolder == Folder)
        {
            yield return ("failedFolder", "The failed folder must not be the folder that is read: files would be read again.");
        }

        if (Pattern.Length > 0 && !PatternRegex().IsMatch(Pattern))
        {
            yield return ("pattern", "A file pattern such as *.xml: letters, digits, . _ - and the wildcards * and ?.");
        }
    }

    /// <summary>Whether a file name matches the step's pattern (case-insensitive; no pattern matches every file).</summary>
    public bool Matches(string fileName) =>
        Pattern.Length == 0 || Regex.IsMatch(fileName, "^" + Regex.Escape(Pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>An absolute remote folder: starts with <c>/</c>, safe characters only, no <c>.</c> or <c>..</c> parts.</summary>
    public static bool IsValidFolder(string folder) =>
        folder.Length is > 0 and <= MaxFolderLength && FolderRegex().IsMatch(folder) && !folder.Split('/').Any(p => p is "." or "..");

    /// <summary>Trimmed, without a trailing slash (except the root).</summary>
    public static string NormaliseFolder(string folder)
    {
        var trimmed = folder.Trim();
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static int? Integer(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    [GeneratedRegex(@"^/[A-Za-z0-9._~/ -]*$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._*?-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex PatternRegex();
}

/// <summary>The Worker's SFTP folder input settings (section <c>SftpInput</c>).</summary>
public sealed class SftpInputOptions
{
    public const string Section = "SftpInput";

    /// <summary>Runs started per folder per poll; the rest wait for the next poll.</summary>
    public int MaxFilesPerPoll { get; set; } = 25;

    /// <summary>Entries listed per poll.</summary>
    public int MaxListedPerPoll { get; set; } = 1000;

    /// <summary>The largest file read; a larger one is moved to the failed folder without a run.</summary>
    public long MaxFileBytes { get; set; } = 10L * 1024 * 1024;

    /// <summary>A file changed more recently than this (by the server's clock) may still be being written, and is left for a later poll.</summary>
    public TimeSpan MinFileAge { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a Worker holds a folder it is polling; after that another Worker may poll it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>A regular file in the watched folder.</summary>
public sealed record SftpRemoteFile(string Name, long Size, DateTimeOffset Modified);

/// <summary>A failure of an SFTP folder poll, with Verso's code (<see cref="SftpMessages"/>).</summary>
public sealed class SftpInputException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>One signed-in connection to a server for an SFTP folder poll (opened by <see cref="ISftpClient.OpenFolderAsync"/>).</summary>
public interface ISftpFolderSession : IAsyncDisposable
{
    /// <summary>The regular files of <paramref name="folder"/> (no folders, links or names starting with <c>.</c>), at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<SftpRemoteFile>> ListAsync(string folder, int max, CancellationToken ct);

    /// <summary>The file's bytes, or null when it is larger than <paramref name="maxBytes"/>.</summary>
    Task<byte[]?> ReadAsync(string folder, string name, long maxBytes, CancellationToken ct);

    /// <summary>
    /// Moves the file into <paramref name="toFolder"/> under its own name, or under <paramref name="otherName"/> when a file of that name is already there.
    /// Throws <see cref="SftpInputException"/> when it can't.
    /// </summary>
    Task MoveAsync(string folder, string name, string toFolder, string otherName, CancellationToken ct);
}

internal static class SftpInputNodes
{
    /// <summary>The SFTP folder input of a published definition (one of its inputs, ADR 0055), or null.</summary>
    public static WorkflowNode? StartStep(string definition) =>
        WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => n.Type == NodeCatalog.SftpFolder);
}
