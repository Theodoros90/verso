using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Ingestion;

/// <summary>
/// The ZIP settings of a Folder, SFTP folder or FTPS folder input (ADR 0072): <c>zip</c> <c>refuse</c> (the default, and every step saved before) or
/// <c>unpack</c>, and <c>zipBadEntries</c> <c>refuse-zip</c> (the default) or <c>skip</c>.
/// </summary>
public sealed record ZipSettings(bool Unpack, bool SkipBadEntries)
{
    public const string Refuse = "refuse";
    public const string UnpackValue = "unpack";
    public const string BadEntriesRefuse = "refuse-zip";
    public const string BadEntriesSkip = "skip";

    public static readonly ZipSettings Off = new(false, false);

    public static ZipSettings Parse(JsonElement config) =>
        new(Text(config, "zip") == UnpackValue, Text(config, "zipBadEntries") == BadEntriesSkip);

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
        string zipName, byte[] content, ZipSettings settings, long maxEntryBytes, Func<string, byte[], (JsonDocument? Data, string? Reason)> dataOf)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(dataOf);
        var (entries, problem) = ZipPackage.Unpack(content, new ZipLimits(maxEntryBytes));
        if (entries is null)
        {
            return (null, problem);
        }

        var accepted = new List<(ZipEntryFile Entry, JsonObject Data)>();
        var skipped = 0;
        foreach (var entry in entries)
        {
            var (data, reason) = ZipPackage.IsZipName(entry.Name) ? (null, "file.unsupported_type") : dataOf(entry.Name, entry.Content);
            JsonObject? fields;
            using (data)
            {
                fields = data is null ? null : JsonNode.Parse(data.RootElement.GetRawText()) as JsonObject;
            }

            if (fields is not null)
            {
                // Checked before any run starts, so a ZIP is never half run because one file's data is over the run data limit.
                fields[ReservedKey] = ZipField(zipName, entry.Name, entry.Number, entries.Count);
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

                return (null, new ZipProblem("zip.entry_refused", $"File {entry.Number} in the ZIP can't start a run ({reason ?? "file.invalid_json"}); nothing in the ZIP was run."));
            }

            accepted.Add((entry, fields));
        }

        if (accepted.Count == 0)
        {
            return (null, new ZipProblem("zip.no_entries", "No file in the ZIP can start a run."));
        }

        var runs = new List<ZipRun>(accepted.Count);
        for (var i = 0; i < accepted.Count; i++)
        {
            var (entry, fields) = accepted[i];
            fields[ReservedKey] = ZipField(zipName, entry.Name, i + 1, accepted.Count);
            runs.Add(new ZipRun(i + 1, JsonDocument.Parse(fields.ToJsonString())));
        }

        return (new ZipRuns(runs, skipped, entries.Sum(e => e.Content.LongLength)), null);
    }

    private static JsonObject ZipField(string zipName, string entryName, int number, int of) => new()
    {
        ["name"] = zipName,
        ["entry"] = entryName,
        ["number"] = number,
        ["of"] = of,
    };

    /// <summary>
    /// A run key for the <paramref name="number"/>-th run of a ZIP whose own key is <paramref name="zipKey"/>: <paramref name="prefix"/> and the first 32 hex
    /// characters of a SHA-256 of both. Stable, so a second poll or a restart finds the same runs.
    /// </summary>
    public static string EntryKey(string prefix, string zipKey, int number) =>
        prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{zipKey}/{number}")))[..32];
}
