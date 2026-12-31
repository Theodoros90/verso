using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Verso.Application.Executions;

/// <summary>
/// The Lookup / enrich data step (ADR 0032): where it looks a record up, the table and column names of a database lookup, the one SELECT Verso writes
/// for it, and storing the record found at the step's result field. Names are letters, digits and _ only and are written unquoted, so nothing typed
/// into the step can become SQL; the key itself is always the parameter @key.
/// </summary>
public static partial class LookupEnrichStep
{
    public const string SourceNone = "none";
    public const string SourceDatabase = "database";
    public const string SourceApi = "api";
    public const string SourceSharePoint = "sharepoint";
    public const int MaxColumns = 50;
    public const int MaxColumnsText = 4000;

    /// <summary>Where the step looks up: none (simulated, also for a step saved before ADR 0032), database, api or sharepoint (ADR 0097).</summary>
    public static string Source(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("source", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is SourceDatabase or SourceApi or SourceSharePoint ? v.GetString()! : SourceNone;

    /// <summary>Null when <paramref name="table"/> is a name or schema.name, each part letters, digits and _ (not starting with a digit, at most 128).</summary>
    public static string? ValidateTable(string table)
    {
        var parts = table.Split('.');
        if (parts.Length > 2 || !parts.All(p => Identifier().IsMatch(p)))
        {
            return $"'{table}' isn't a table name Verso can use: write it as name or schema.name, with letters, digits and _ only (no spaces, quotes or brackets).";
        }

        return parts.FirstOrDefault(SqlGuard.IsForbiddenWord) is { } word ? ForbiddenName(word) : null;
    }

    /// <summary>Null when <paramref name="column"/> is one name of letters, digits and _ (not starting with a digit, at most 128) that the SQL check allows.</summary>
    public static string? ValidateColumn(string column)
    {
        if (!Identifier().IsMatch(column))
        {
            return $"'{column}' isn't a column name Verso can use: letters, digits and _ only (no spaces, quotes or brackets).";
        }

        return SqlGuard.IsForbiddenWord(column) ? ForbiddenName(column) : null;
    }

    private static string ForbiddenName(string word) =>
        $"'{word}' is a SQL command word, and Verso writes names without quotes, so its read-only check would refuse the lookup. Use a Query database step with the name quoted instead.";

    /// <summary>The columns to bring back, separated by commas or lines; 1..<see cref="MaxColumns"/>, each a valid name, none twice.</summary>
    public static (IReadOnlyList<string> Columns, string? Problem) ParseColumns(string? text)
    {
        var columns = (text ?? "").Split([',', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (columns.Length == 0)
        {
            return ([], "List at least one column to bring back.");
        }

        if (columns.Length > MaxColumns)
        {
            return ([], $"Bring back at most {MaxColumns} columns.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (ValidateColumn(column) is { } problem)
            {
                return ([], problem);
            }

            if (!seen.Add(column))
            {
                return ([], $"'{column}' is listed more than once.");
            }
        }

        return (columns, null);
    }

    /// <summary>The one SELECT of a database lookup. Every name was checked by <see cref="ValidateTable"/> / <see cref="ValidateColumn"/>; the key is @key.</summary>
    public static string BuildSql(string table, string matchColumn, IReadOnlyList<string> columns) =>
        $"SELECT {string.Join(", ", columns)} FROM {table} WHERE {matchColumn} = @key";

    /// <summary>
    /// The data with <paramref name="value"/> at the dotted <paramref name="path"/>; objects on the way are created, and a value that isn't one is replaced
    /// (as Map fields does). Data whose root isn't a record fails the step (not retryable).
    /// </summary>
    public static JsonElement WithValue(JsonElement data, string path, JsonNode? value)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new StepException("lookup.data_not_object", "The run's data isn't a record (a JSON object), so the record found can't be added to it.", retryable: false);
        }

        var root = (JsonObject)JsonNode.Parse(data.GetRawText())!;
        var segments = path.Split('.');
        var node = root;
        foreach (var segment in segments[..^1])
        {
            if (node[segment] is not JsonObject child)
            {
                child = [];
                node[segment] = child;
            }

            node = child;
        }

        node[segments[^1]] = value;
        return JsonSerializer.Deserialize<JsonElement>(root.ToJsonString());
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
