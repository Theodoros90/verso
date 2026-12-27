using System.Globalization;
using System.Text.Json;
using Verso.Application.Ingestion;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

public enum ExcelColumnType
{
    /// <summary>As the value is in the data: text stays text, a number is a number, true / false a Yes / No cell.</summary>
    Auto,
    Text,
    Number,
    Date,
}

/// <summary>One column of the sheet: its header, the data path of its value inside each list item, and how the value is stored.</summary>
public sealed record ExcelColumn(string Header, string Path, ExcelColumnType Type);

/// <summary>
/// The list-and-columns half of the Generate Excel and Add rows to Excel steps (ADR 0065): the <c>columns</c> setting (one <c>Header = path</c> or
/// <c>Header = path | number</c> per line) and the rows made from the run's list. Issues name the row, the column and the data path, never a value.
/// </summary>
public static class ExcelRows
{
    public const int MaxIssues = 20;

    /// <summary>The rows a single step execution writes: the sheet's own limit less its header.</summary>
    public const int MaxRows = ExcelWorkbookWriter.MaxRows - 1;

    public static readonly IReadOnlyDictionary<string, ExcelColumnType> TypeKeys = new Dictionary<string, ExcelColumnType>(StringComparer.OrdinalIgnoreCase)
    {
        ["auto"] = ExcelColumnType.Auto,
        ["text"] = ExcelColumnType.Text,
        ["number"] = ExcelColumnType.Number,
        ["date"] = ExcelColumnType.Date,
    };

    /// <summary>
    /// Reads the columns setting. A line is <c>Header = path</c>, or <c>Header = path | text</c> (also <c>number</c>, <c>date</c> or <c>auto</c>, the default).
    /// Headers are 1 to 255 characters, different from each other ignoring capitals; paths are valid data paths. Returns the first problem, in words for the author.
    /// </summary>
    public static (IReadOnlyList<ExcelColumn> Columns, string? Problem) ParseColumns(string? text)
    {
        var columns = new List<ExcelColumn>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0)
            {
                return (columns, $"'{Short(line)}' needs the form Header = data.path.");
            }

            var header = line[..equals].Trim();
            var rest = line[(equals + 1)..];
            var type = ExcelColumnType.Auto;
            var bar = rest.LastIndexOf('|');
            if (bar >= 0)
            {
                var typeName = rest[(bar + 1)..].Trim();
                if (!TypeKeys.TryGetValue(typeName, out type))
                {
                    return (columns, $"Column '{Short(header)}': '{Short(typeName)}' isn't a type. Use text, number, date or auto.");
                }

                rest = rest[..bar];
            }

            var path = rest.Trim();
            if (header.Length is 0 or > 255 || header.Any(char.IsControl))
            {
                return (columns, "A column header is 1 to 255 characters, without line breaks.");
            }

            if (path.Length == 0 || !DataPath.IsValid(path))
            {
                return (columns, $"Column '{Short(header)}': '{Short(path)}' isn't a valid data path (such as amount or customer.name).");
            }

            if (!seen.Add(header))
            {
                return (columns, $"The header '{Short(header)}' is listed more than once.");
            }

            if (columns.Count == ExcelWorkbookWriter.MaxColumns)
            {
                return (columns, $"At most {ExcelWorkbookWriter.MaxColumns} columns.");
            }

            columns.Add(new ExcelColumn(header, path, type));
        }

        return (columns, columns.Count == 0 ? "List at least one column, such as Name = customer.name." : null);
    }

    /// <summary>
    /// The rows for the list at <paramref name="listPath"/>: one per item, one cell per column, an empty cell where the item has no value. Null rows and
    /// issues (a missing or non-list value, an item that isn't an object, a value that doesn't fit its column) when the data can't make them.
    /// </summary>
    public static (IReadOnlyList<IReadOnlyList<ExcelCell>>? Rows, IReadOnlyList<object> Issues) Build(JsonElement data, string listPath, IReadOnlyList<ExcelColumn> columns)
    {
        var issues = new List<object>();
        if (!DataPath.IsValid(listPath) || !DataPath.TryResolve(data, listPath, out var list))
        {
            return (null, [Issue("excel.list_missing", $"The data has no list at '{Short(listPath)}'.", listPath)]);
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            return (null, [Issue("excel.list_invalid", $"'{Short(listPath)}' is not a list.", listPath)]);
        }

        var count = list.GetArrayLength();
        if (count > MaxRows)
        {
            return (null, [Issue("excel.too_many_rows", $"The list has {count:N0} items; a sheet written by Verso holds at most {MaxRows:N0} rows.", listPath)]);
        }

        var rows = new List<IReadOnlyList<ExcelCell>>(count);
        var number = 0;
        foreach (var item in list.EnumerateArray())
        {
            number++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                Add(issues, Issue("excel.row_invalid", $"Item {number} of '{Short(listPath)}' is not an object with fields.", listPath));
                continue;
            }

            var cells = new ExcelCell[columns.Count];
            for (var c = 0; c < columns.Count; c++)
            {
                if (DataPath.TryResolve(item, columns[c].Path, out var value))
                {
                    cells[c] = Cell(value, columns[c], number, issues);
                }
            }

            rows.Add(cells);
        }

        return issues.Count > 0 ? (null, issues) : (rows, issues);
    }

    private static ExcelCell Cell(JsonElement value, ExcelColumn column, int row, List<object> issues)
    {
        var (cell, code, why) = Convert(value, column.Type);
        if (code is not null)
        {
            Add(issues, Issue(code, $"Item {row}, column '{Short(column.Header)}' ({column.Path}): {why}.", column.Path));
        }

        return cell;
    }

    /// <summary>One value as a cell of the given type, or an empty cell with the issue code and the reason (which never repeats the value).</summary>
    internal static (ExcelCell Cell, string? Code, string? Why) Convert(JsonElement value, ExcelColumnType type)
    {
        static (ExcelCell, string?, string?) Bad(string code, string why) => (default, code, why);
        static (ExcelCell, string?, string?) Good(ExcelCell cell) => (cell, null, null);

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()!;
                return type switch
                {
                    ExcelColumnType.Number => double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
                        ? Good(ExcelCell.FromNumber(parsed)) : Bad("excel.value_invalid", "the value is not a number"),
                    ExcelColumnType.Date => ExcelCell.TryParseDate(text.Trim(), out var date) ? Good(date) : Bad("excel.value_invalid", "the value is not a date written yyyy-mm-dd"),
                    _ => text.Length > ExcelWorkbookWriter.MaxCellTextLength
                        ? Bad("excel.value_too_long", $"the text is longer than {ExcelWorkbookWriter.MaxCellTextLength:N0} characters") : Good(ExcelCell.FromText(text)),
                };

            case JsonValueKind.Number:
                return type switch
                {
                    ExcelColumnType.Date => Bad("excel.value_invalid", "a number is not a date"),
                    ExcelColumnType.Text => Good(ExcelCell.FromText(value.GetRawText())),
                    _ => double.IsFinite(value.GetDouble()) ? Good(ExcelCell.FromNumber(value.GetDouble())) : Bad("excel.value_invalid", "the number is out of range"),
                };

            case JsonValueKind.True or JsonValueKind.False:
                var flag = value.ValueKind == JsonValueKind.True;
                return type switch
                {
                    ExcelColumnType.Text => Good(ExcelCell.FromText(flag ? "TRUE" : "FALSE")),
                    ExcelColumnType.Auto => Good(ExcelCell.FromBoolean(flag)),
                    _ => Bad("excel.value_invalid", "true / false does not fit this column type"),
                };

            default:
                return Bad("excel.value_not_scalar", "the value is a group or a list, not a single value");
        }
    }

    private static void Add(List<object> issues, object issue)
    {
        if (issues.Count < MaxIssues)
        {
            issues.Add(issue);
        }
    }

    private static object Issue(string code, string message, string field) => new { code, message, field };

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
