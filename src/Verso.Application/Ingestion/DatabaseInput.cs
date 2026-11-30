using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verso.Application.Workflows;

namespace Verso.Application.Ingestion;

/// <summary>The settings of a Database query input with a connection (ADR 0025). A step without a connection stays simulated.</summary>
public sealed record DatabaseInputSettings(string Connection, string Sql, string KeyColumn, string Cron, string TimeZone, int MaxRows, int TimeoutSeconds)
{
    public const int DefaultMaxRows = 100;
    public const int DefaultTimeoutSeconds = 30;
    public const int MaxKeyColumnLength = 128;

    /// <summary>The cron and the time zone as one text, so the Worker sees when a published schedule changed.</summary>
    public string Schedule => $"{Cron} | {TimeZone}";

    /// <summary>Null when the step has no connection (simulated: runs are submitted to the API).</summary>
    public static DatabaseInputSettings? Parse(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object || Text(config, "connection") is not { Length: > 0 } connection)
        {
            return null;
        }

        return new DatabaseInputSettings(
            connection,
            Text(config, "sql") ?? "",
            Text(config, "keyColumn") ?? "",
            Text(config, "cron") ?? "",
            Text(config, "tz") is { Length: > 0 } tz ? tz : "UTC",
            Number(config, "maxRows") ?? DefaultMaxRows,
            Number(config, "timeoutSeconds") ?? DefaultTimeoutSeconds);
    }

    private static string? Text(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    private static int? Number(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;
}

/// <summary>The Worker's Database query input settings (section <c>DatabaseInput</c>).</summary>
public sealed class DatabaseInputOptions
{
    public const string Section = "DatabaseInput";

    /// <summary>After a failed poll, the next try comes this much later (never after the next scheduled time); never below one minute.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a Worker holds a workflow it is polling; after that another Worker may poll it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan EffectiveRetryInterval => RetryInterval < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : RetryInterval;
}

/// <summary>The identity recorded on runs started by a Database query input.</summary>
public sealed class DatabaseInputUser : ICurrentUser
{
    public const string ActorId = "verso.database-input";
    public const string ActorName = "Database query input";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>Run keys and key values of the Database query input.</summary>
public static class DatabaseInputKeys
{
    public const string RunKeyPrefix = "dbrow:";
    public const int MaxKeyLength = 200;

    /// <summary><c>dbrow:</c> and the first 32 hex characters of a SHA-256 of the connection, key column and key value: stable, and names nothing.</summary>
    public static string RunKey(string connectionKey, string keyColumn, string keyValue) =>
        RunKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{connectionKey}\n{keyColumn}\n{keyValue}")))[..32];

    /// <summary>
    /// The key value as stable text: text, whole and decimal numbers, GUIDs and dates / times. Null for a null, another type, an empty text or a text
    /// longer than <see cref="MaxKeyLength"/> (the row is then skipped).
    /// </summary>
    public static string? Text(object? value)
    {
        var text = value switch
        {
            string s => s,
            byte or sbyte or short or ushort or int or uint or long or ulong => Convert.ToString(value, CultureInfo.InvariantCulture),
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            Guid g => g.ToString("D"),
            DateTime t => t.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset o => o.ToString("O", CultureInfo.InvariantCulture),
            _ => null,
        };
        return text is { Length: > 0 and <= MaxKeyLength } ? text : null;
    }
}

internal static class DatabaseInputNodes
{
    /// <summary>The Database query input of a published definition, or null.</summary>
    public static WorkflowNode? StartStep(string definition) =>
        WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => n.Type == NodeCatalog.DatabaseQuery);
}
