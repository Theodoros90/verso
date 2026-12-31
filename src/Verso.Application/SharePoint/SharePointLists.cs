using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;

namespace Verso.Application.SharePoint;

/// <summary>A list of a site, by Microsoft's ids.</summary>
public sealed record SharePointListRef(string SiteId, string ListId);

/// <summary>One item of a list, without its values.</summary>
public sealed record SharePointListEntry(string Id, DateTimeOffset Created);

/// <summary>One condition of a SharePoint list input's filter: a column, a comparison, how the value is written and the value itself.</summary>
public sealed record SharePointCondition(string Column, string Comparison, string Type, string Value);

/// <summary>
/// The column names and filters of SharePoint lists (ADR 0097, stage 3). Verso writes every filter itself: a column is letters, digits and _ only, and a
/// value is always a quoted text (its quotes doubled) or a number Verso has read, so neither can become part of the filter's syntax.
/// </summary>
public static partial class SharePointListRules
{
    public const int MaxColumns = 50;
    public const int MaxColumnsText = 4000;
    public const int MaxColumnLength = 128;
    public const int MaxConditions = 5;
    public const int MaxValueLength = 255;

    public const string TypeText = "text";
    public const string TypeNumber = "number";
    public const string TypeDate = "date";
    public const string StartsWith = "startswith";

    public const string ColumnPattern = "^[A-Za-z_][A-Za-z0-9_]{0,127}$";

    public static readonly IReadOnlyDictionary<string, string> Comparisons = new Dictionary<string, string>
    {
        ["eq"] = "equals",
        ["ne"] = "is not",
        ["gt"] = "greater than",
        ["ge"] = "greater than or equal to",
        ["lt"] = "less than",
        ["le"] = "less than or equal to",
        [StartsWith] = "starts with",
    };

    public static readonly IReadOnlyDictionary<string, string> ValueTypes = new Dictionary<string, string>
    {
        [TypeText] = "Text",
        [TypeNumber] = "Number",
        [TypeDate] = "Date",
    };

    public static bool IsColumn(string name) => ColumnRegex().IsMatch(name);

    /// <summary>A list's title: SharePoint allows more characters there than in file names, so only its length and control characters are checked.</summary>
    public static bool IsValidList(string name) => name.Trim().Length > 0 && name.Length <= SharePointRules.MaxNameLength && !name.Any(char.IsControl);

    internal static string ColumnProblem(string name) =>
        $"'{(name.Length > 40 ? name[..40] + "…" : name)}' isn't an internal column name: letters, digits and _ only, such as LoanNumber or Loan_x0020_Number.";

    /// <summary>The columns to bring back, separated by commas or lines: 1..<see cref="MaxColumns"/> internal names, none twice.</summary>
    public static (IReadOnlyList<string> Columns, string? Problem) ParseColumns(string? text)
    {
        var columns = (text ?? "").Split([',', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return columns.Length == 0 ? ([], "List at least one column to bring back.")
            : columns.Length > MaxColumns ? ([], $"Bring back at most {MaxColumns} columns.")
            : columns.FirstOrDefault(c => !IsColumn(c)) is { } bad ? ([], ColumnProblem(bad))
            : columns.GroupBy(c => c, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice ? ([], $"'{twice.Key}' is listed more than once.")
            : (columns, null);
    }

    /// <summary>Why a condition can't be used, as (its setting, message), or null.</summary>
    public static (string Field, string Message)? ConditionProblem(SharePointCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return !IsColumn(condition.Column) ? ("column", ColumnProblem(condition.Column))
            : !Comparisons.ContainsKey(condition.Comparison) ? ("comparison", "Choose a comparison.")
            : condition.Comparison == StartsWith && condition.Type != TypeText ? ("comparison", "Only text can start with something.")
            : Literal(condition.Type, condition.Value) is null ? ("value", condition.Type switch
            {
                TypeNumber => "Enter a number such as 1000 or 12.5.",
                TypeDate => "Enter a date such as 2026-12-31, or a time in UTC such as 2026-12-31T08:00:00Z.",
                _ => $"Enter a text of at most {MaxValueLength} characters.",
            })
            : null;
    }

    /// <summary>The conditions as one filter, all of which must hold; empty without conditions. Every one was checked by <see cref="ConditionProblem"/>.</summary>
    public static string Filter(IReadOnlyList<SharePointCondition> conditions) => string.Join(" and ", conditions.Select(c =>
    {
        if (ConditionProblem(c) is not null)
        {
            throw new SharePointException("sharepoint.bad_settings");
        }

        var literal = Literal(c.Type, c.Value);
        return c.Comparison == StartsWith ? $"startswith(fields/{c.Column},{literal})" : $"fields/{c.Column} {c.Comparison} {literal}";
    }));

    /// <summary>The value as it stands in a filter, or null when it isn't one of its type.</summary>
    internal static string? Literal(string type, string value)
    {
        switch (type)
        {
            case TypeText:
                return value.Trim().Length > 0 && value.Length <= MaxValueLength && !value.Any(char.IsControl) && Executions.ApiFetchStep.IsValidText(value)
                    ? $"'{value.Replace("'", "''", StringComparison.Ordinal)}'"
                    : null;
            case TypeNumber:
                return Number(value) is { } number ? number.ToString(CultureInfo.InvariantCulture) : null;
            case TypeDate:
                return DateTime.TryParseExact(value.Trim(), ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss'Z'"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    ? $"'{at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}'"
                    : null;
            default:
                return null;
        }
    }

    internal static decimal? Number(string text) =>
        decimal.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;

    [GeneratedRegex(ColumnPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ColumnRegex();
}

/// <summary>The SharePoint settings of a Lookup / enrich step, read from its config.</summary>
public sealed record SharePointLookupSettings(string Connection, string Site, string List, string MatchColumn, string ColumnType, string Columns)
{
    public bool Number => ColumnType == SharePointListRules.TypeNumber;

    public IReadOnlyList<string> ColumnList => SharePointListRules.ParseColumns(Columns).Columns;

    public static SharePointLookupSettings Parse(JsonElement config) => new(
        Text(config, "sharePointConnection"), SharePointRules.NormaliseSite(Text(config, "site")) ?? Text(config, "site"), Text(config, "list"), Text(config, "listColumn"),
        Text(config, "listColumnType") == SharePointListRules.TypeNumber ? SharePointListRules.TypeNumber : SharePointListRules.TypeText, Text(config, "listColumns"));

    /// <summary>Everything missing or wrong, as (setting, message): the schema can't require settings of one source only.</summary>
    public IEnumerable<(string Field, string Message)> Problems()
    {
        if (Connection.Length == 0)
        {
            yield return ("sharePointConnection", "Choose the SharePoint connection to look the record up through.");
        }

        if (SharePointRules.NormaliseSite(Site) is null)
        {
            yield return ("site", "Choose one of the connection's sites.");
        }

        if (!SharePointListRules.IsValidList(List))
        {
            yield return ("list", "Enter the list's name as SharePoint shows it, such as Customers.");
        }

        if (!SharePointListRules.IsColumn(MatchColumn))
        {
            yield return ("listColumn", MatchColumn.Length == 0 ? "Type the internal name of the column that must equal the lookup key." : SharePointListRules.ColumnProblem(MatchColumn));
        }

        if (SharePointListRules.ParseColumns(Columns).Problem is { } columnsProblem)
        {
            yield return ("listColumns", columnsProblem);
        }
    }

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>Look one item up in a list. <see cref="Value"/> is the key as text; <see cref="Number"/>: the match column holds numbers.</summary>
public sealed record SharePointLookupRequest(string Connection, string Site, string List, string MatchColumn, bool Number, string Value, IReadOnlyList<string> Columns);

/// <summary>How many items matched (2 means two or more) and the columns of the one that did.</summary>
public sealed record SharePointLookupResult(int Matches, JsonObject? Record);

/// <summary>Looks one list item up for a run. Problems with the connection or the service are <see cref="SharePointException"/>.</summary>
public interface ISharePointLookup
{
    Task<SharePointLookupResult> FindAsync(SharePointLookupRequest request, CancellationToken ct);
}

/// <summary>
/// The SharePoint source of Lookup / enrich data (ADR 0097, point 6; Worker only): the checks of the other SharePoint steps, then one filtered request. The
/// item found is compared with the key again, so a filter SharePoint ignored can never put another customer's record in a run.
/// </summary>
public sealed class SharePointLookup(IVersoDbContext db, ISecretProtector secrets, ISharePointClient client) : ISharePointLookup
{
    public async Task<SharePointLookupResult> FindAsync(SharePointLookupRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var filter = SharePointListRules.Filter(
            [new SharePointCondition(request.MatchColumn, "eq", request.Number ? SharePointListRules.TypeNumber : SharePointListRules.TypeText, request.Value)]);
        var connection = await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == request.Connection, ct);
        var settings = SharePointConnectionChecks.Settings(connection, secrets, request.Site);
        await using var session = await client.OpenAsync(settings, ct);
        var list = await session.FindListAsync(request.Site, request.List, ct);
        var items = await session.FindItemsAsync(list, filter, [.. request.Columns.Append(request.MatchColumn).Distinct(StringComparer.Ordinal)], ct);
        if (!items.All(i => Matches(i[request.MatchColumn], request)))
        {
            throw new SharePointException("sharepoint.answer_mismatch");
        }

        if (items.Count != 1)
        {
            return new SharePointLookupResult(Math.Min(items.Count, 2), null);
        }

        var record = items[0];
        if (!request.Columns.Contains(request.MatchColumn, StringComparer.Ordinal))
        {
            record.Remove(request.MatchColumn);
        }

        return new SharePointLookupResult(1, record);
    }

    /// <summary>SharePoint compares text ignoring capitals and spaces at the end.</summary>
    private static bool Matches(JsonNode? value, SharePointLookupRequest request) => value?.GetValueKind() switch
    {
        JsonValueKind.String when !request.Number => string.Equals(value.GetValue<string>().TrimEnd(), request.Value.TrimEnd(), StringComparison.OrdinalIgnoreCase),
        JsonValueKind.Number when request.Number => JsonSerializer.Deserialize<JsonElement>(value.ToJsonString()).TryGetDecimal(out var number) && number == SharePointListRules.Number(request.Value),
        _ => false,
    };
}
