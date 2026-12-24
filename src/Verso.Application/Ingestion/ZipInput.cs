using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Ingestion;

/// <summary>
/// The archive settings of a Folder, SFTP folder or FTPS folder input (ADR 0072 and addendum 1): <c>zip</c> <c>refuse</c> (the default, and every
/// step saved before) or <c>unpack</c>; <c>zipBadEntries</c> <c>refuse-zip</c> (the default) or <c>skip</c>; and <c>archiveFormats</c> <c>zip</c>
/// (the default, and every step saved before: only ZIP files are unpacked) or <c>zip-7z-rar</c>.
/// </summary>
public sealed record ZipSettings(bool Unpack, bool SkipBadEntries, bool SevenZipAndRar = false)
{
    public const string Refuse = "refuse";
    public const string UnpackValue = "unpack";
    public const string BadEntriesRefuse = "refuse-zip";
    public const string BadEntriesSkip = "skip";
    public const string FormatsZip = "zip";
    public const string FormatsAll = "zip-7z-rar";

    public static readonly ZipSettings Off = new(false, false);

    public static ZipSettings Parse(JsonElement config) =>
        new(Text(config, "zip") == UnpackValue, Text(config, "zipBadEntries") == BadEntriesSkip, Text(config, "archiveFormats") == FormatsAll);

    /// <summary>The format to unpack a file of this name as, or null when the step doesn't unpack it (off, not an archive, or a format not chosen).</summary>
    public ArchiveFormat? Unpacks(string? fileName) =>
        !Unpack ? null : ArchiveFormats.Of(fileName) is { } format && (format == ArchiveFormat.Zip || SevenZipAndRar) ? format : null;

    /// <summary>The formats unpacked, for the publish audit: <c>["zip"]</c> or <c>["zip", "7z", "rar"]</c>.</summary>
    public string[] FormatCodes => SevenZipAndRar ? ["zip", "7z", "rar"] : ["zip"];

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>One run to start from a ZIP: the entry's number among the accepted files and the run's data (with <c>zip</c> added).</summary>
public sealed record ZipRun(int Number, JsonDocument Data);

/// <summary>The runs a ZIP starts, with what was left out. Dispose it to free the data.</summary>
public sealed class ZipRuns(IReadOnlyList<ZipRun> runs, int skipped, long unpackedBytes) : IDisposable
{
    public IReadOnlyList<ZipRun> Runs { get; } = runs;
    public int Skipped { get; } = skipped;
    public long UnpackedBytes { get; } = unpackedBytes;

    public void Dispose()
    {
        foreach (var run in Runs)
        {
            run.Data.Dispose();
        }
    }
}

/// <summary>
/// Turns a ZIP received by a Folder, SFTP folder or FTPS folder input into one run per file inside (ADR 0072): each entry gets the data the input
/// gives a file of that name on its own, plus <c>zip: { name, entry, number, of }</c> (a <c>zip</c> field of a JSON file is replaced). An entry the input
/// can't take refuses the whole ZIP (<c>zip.entry_refused</c>) unless the step skips such entries; ZIPs inside a ZIP are never opened.
/// </summary>
public static class ZipInput
{
    public const string ReservedKey = "zip";

    /// <summary><c>{ workflowKey, input, sha256, size, entries, skipped, unpackedBytes }</c>: counts and the ZIP's hash, never a name or content.</summary>
    public const string UnpackedAction = "ZipUnpacked";

    public static (ZipRuns? Runs, ZipProblem? Problem) Prepare(
        string zipName, byte[] content, ZipSettings settings, long maxEntryBytes, Func<string, byte[], (JsonDocument? Data, string? Reason)> dataOf,
        ArchiveFormat format = ArchiveFormat.Zip, IArchiveReader? reader = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(dataOf);
        var (entries, problem) = ArchivePackage.Unpack(format, content, new ZipLimits(maxEntryBytes), reader);
        var noun = ArchiveFormats.Noun(format);
        if (entries is null)
        {
            return (null, problem);
        }

        var accepted = new List<(ZipEntryFile Entry, JsonObject Data)>();
        var skipped = 0;
        foreach (var entry in entries)
        {
            var (data, reason) = ArchiveFormats.IsArchiveName(entry.Name) ? (null, "file.unsupported_type") : dataOf(entry.Name, entry.Content);
            JsonObject? fields;
            using (data)
            {
                fields = data is null ? null : JsonNode.Parse(data.RootElement.GetRawText()) as JsonObject;
            }

            if (fields is not null)
            {
                // Checked before any run starts, so a ZIP is never half run because one file's data is over the run data limit.
                fields[ReservedKey] = ZipField(zipName, entry.Name, entry.Number, entries.Count, format);
                if (fields.ToJsonString().Length > Executions.ExecutionService.MaxDataChars)
                {
                    (fields, reason) = (null, "file.data_refused");
                }
            }

            if (fields is null)
            {
                if (settings.SkipBadEntries)
                {
                    skipped++;
                    continue;
                }

                return (null, new ZipProblem("zip.entry_refused", $"File {entry.Number} in the {noun} can't start a run ({reason ?? "file.invalid_json"}); nothing in the {noun} was run."));
            }

            accepted.Add((entry, fields));
        }

        if (accepted.Count == 0)
        {
            return (null, new ZipProblem("zip.no_entries", $"No file in the {noun} can start a run."));
        }

        var runs = new List<ZipRun>(accepted.Count);
        for (var i = 0; i < accepted.Count; i++)
        {
            var (entry, fields) = accepted[i];
            fields[ReservedKey] = ZipField(zipName, entry.Name, i + 1, accepted.Count, format);
            runs.Add(new ZipRun(i + 1, JsonDocument.Parse(fields.ToJsonString())));
        }

        return (new ZipRuns(runs, skipped, entries.Sum(e => e.Content.LongLength)), null);
    }

    /// <summary>The reserved <c>zip</c> field of a run started from an archive: <c>{ name, entry, number, of, format }</c>, <c>format</c> <c>zip</c>, <c>7z</c> or <c>rar</c>.</summary>
    public static JsonObject ZipField(string zipName, string entryName, int number, int of, ArchiveFormat format = ArchiveFormat.Zip) => new()
    {
        ["name"] = zipName,
        ["entry"] = entryName,
        ["number"] = number,
        ["of"] = of,
        ["format"] = ArchiveFormats.Code(format),
    };

    /// <summary>
    /// A run key for the <paramref name="number"/>-th run of a ZIP whose own key is <paramref name="zipKey"/>: <paramref name="prefix"/> and the first 32 hex
    /// characters of a SHA-256 of both. Stable, so a second poll or a restart finds the same runs.
    /// </summary>
    public static string EntryKey(string prefix, string zipKey, int number) =>
        prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{zipKey}/{number}")))[..32];
}
