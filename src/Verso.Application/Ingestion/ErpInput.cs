using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Workflows;
using Verso.Rendering.Binding;

namespace Verso.Application.Ingestion;

/// <summary>The settings of an ERP connector with an API connection (ADR 0096). A step without a connection stays simulated.</summary>
public sealed record ErpInputSettings(
    string System, string Connection, string Path, string Filter, string Query, string ListPath, string KeyFields, bool IncludeLines,
    string Cron, string TimeZone, int MaxRecords, int TimeoutSeconds)
{
    public const string Dynamics = "dynamics-365";
    public const string Sap = "sap-s4hana";
    public const string NetSuite = "oracle-netsuite";
    public const string Other = "other";

    public const int DefaultMaxRecords = 100;
    public const int DefaultTimeoutSeconds = 30;
    public const int MaxKeyFields = 5;

    /// <summary>Dynamics 365 and SAP answer in OData: Verso adds <c>$filter</c> and <c>$top</c> and knows where the list is.</summary>
    public bool IsOData => System is Dynamics or Sap;

    /// <summary>The cron and the time zone as one text, so the Worker sees when a published schedule changed.</summary>
    public string Schedule => $"{Cron} | {TimeZone}";

    /// <summary>The fields that identify a record. NetSuite's list holds only ids, so there it is always <c>id</c>.</summary>
    public IReadOnlyList<string> Keys =>
        System == NetSuite ? ["id"] : [.. KeyFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>Null when the step has no connection (simulated: runs are submitted to the API).</summary>
    public static ErpInputSettings? Parse(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object || Text(config, "connection") is not { Length: > 0 } connection)
        {
            return null;
        }

        return new ErpInputSettings(
            Text(config, "system"), connection, Text(config, "path"), Text(config, "filter"), Text(config, "query"), Text(config, "listPath"), Text(config, "keyFields"),
            config.TryGetProperty("includeLines", out var lines) && lines.ValueKind == JsonValueKind.True,
            Text(config, "cron"),
            Text(config, "tz") is { Length: > 0 } tz ? tz : "UTC",
            Number(config, "maxRecords") ?? DefaultMaxRecords,
            Number(config, "timeoutSeconds") ?? DefaultTimeoutSeconds);
    }

    private static string Text(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";

    private static int? Number(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;
}

/// <summary>The Worker's ERP connector settings (section <c>ErpInput</c>).</summary>
public sealed class ErpInputOptions
{
    public const string Section = "ErpInput";

    /// <summary>After a failed poll, the next try comes this much later (never after the next scheduled time); never below one minute.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a Worker holds a step it is polling; after that another Worker may poll it. A poll starts no more records after half of it, so it ends in
    /// time; never below five minutes.
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan EffectiveRetryInterval => RetryInterval < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : RetryInterval;

    public TimeSpan EffectiveLease => Lease < TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : Lease;
}

/// <summary>The identity recorded on runs started by an ERP connector.</summary>
public sealed class ErpInputUser : ICurrentUser
{
    public const string ActorId = "verso.erp-connector";
    public const string ActorName = "ERP connector";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>Run keys of the ERP connector.</summary>
public static class ErpInputKeys
{
    public const string RunKeyPrefix = "erp:";

    /// <summary><c>erp:</c> and the first 32 hex characters of a SHA-256 of the connection, path, key fields and key values: stable, and names nothing.</summary>
    public static string RunKey(string connectionKey, string path, IReadOnlyList<string> keyFields, IReadOnlyList<string> keyValues) =>
        RunKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { [connectionKey, path], keyFields, keyValues })))[..32];
}

/// <summary>The request texts of an ERP connector: the filter, the extra query lines (<c>name = value</c>) and the date pieces both may use.</summary>
public static partial class ErpRequestText
{
    public const int MaxQueryLines = 15;

    public static readonly IReadOnlyList<string> DateForms = ["yyyy-MM-dd", "yyyyMMdd", "M/d/yyyy", "d/M/yyyy", "dd.MM.yyyy"];

    /// <summary>Replaces <c>{{today}}</c>, <c>{{today-7}}</c> and <c>{{today-7 | M/d/yyyy}}</c>; without a form the date is written <c>yyyy-MM-dd</c>.</summary>
    public static string Resolve(string text, DateOnly today) =>
        DatePiece().Replace(text, m => today.AddDays(m.Groups["days"].Success ? -int.Parse(m.Groups["days"].Value, CultureInfo.InvariantCulture) : 0)
            .ToString(m.Groups["form"].Success ? m.Groups["form"].Value : "yyyy-MM-dd", CultureInfo.InvariantCulture));

    /// <summary>Why a text with date pieces can't be used, or null.</summary>
    public static string? Problem(string text)
    {
        foreach (Match m in DatePiece().Matches(text))
        {
            if (m.Groups["form"].Success && !DateForms.Contains(m.Groups["form"].Value, StringComparer.Ordinal))
            {
                return $"'{m.Groups["form"].Value}' isn't a date form Verso writes. Use {string.Join(", ", DateForms)}.";
            }
        }

        var rest = DatePiece().Replace(text, "");
        if (rest.Contains("{{", StringComparison.Ordinal) || rest.Contains("}}", StringComparison.Ordinal))
        {
            return "Only dates can be put in here, such as {{today}}, {{today-7}} or {{today-7 | M/d/yyyy}}: the request is made before any run data exists.";
        }

        return text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || !Executions.ApiFetchStep.IsValidText(text) ? "The text has characters that can't be sent." : null;
    }

    /// <summary>The extra query lines, one <c>name = value</c> each, and the first problem in words for the person writing the step.</summary>
    public static (IReadOnlyList<KeyValuePair<string, string>> Items, string? Problem) ParseQuery(string text, string system)
    {
        var items = new List<KeyValuePair<string, string>>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            var name = equals < 0 ? "" : line[..equals].Trim();
            var value = equals < 0 ? "" : line[(equals + 1)..].Trim();
            if (!QueryName().IsMatch(name) || value.Length == 0)
            {
                return (items, "Write each line as name = value, such as sap-client = 100.");
            }

            if (Reserved(system).Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return (items, $"Verso sets '{name}' itself. Use the Filter and Most records settings.");
            }

            if (items.Any(i => i.Key == name))
            {
                return (items, $"'{name}' is listed more than once.");
            }

            if (items.Count == MaxQueryLines)
            {
                return (items, $"At most {MaxQueryLines} lines.");
            }

            if (Problem(value) is { } problem)
            {
                return (items, problem);
            }

            items.Add(new(name, value));
        }

        return (items, null);
    }

    private static string[] Reserved(string system) => system switch
    {
        ErpInputSettings.Dynamics or ErpInputSettings.Sap => ["$filter", "$top", "$skip"],
        ErpInputSettings.NetSuite => ["q", "limit", "offset", "expandSubResources"],
        _ => [],
    };

    /// <summary>One to five field names or dotted paths, separated by commas; null when fine.</summary>
    public static string? KeyFieldsProblem(IReadOnlyList<string> fields) =>
        fields.Count > ErpInputSettings.MaxKeyFields ? $"At most {ErpInputSettings.MaxKeyFields} key fields."
        : fields.FirstOrDefault(f => !DataPath.IsValid(f)) is { } bad ? $"'{bad}' isn't a valid field name."
        : fields.Distinct(StringComparer.Ordinal).Count() != fields.Count ? "A key field is listed more than once."
        : null;

    [GeneratedRegex(@"\{\{\s*today(?:\s*-\s*(?<days>[0-9]{1,3}))?\s*(?:\|\s*(?<form>[A-Za-z/.\-]{1,12})\s*)?\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex DatePiece();

    [GeneratedRegex(@"^[A-Za-z0-9_.$\-\[\]]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex QueryName();
}
