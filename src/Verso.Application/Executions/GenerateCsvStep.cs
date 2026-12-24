using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Generate CSV step (ADR 0075): one row per item of a list, columns from <c>Header = path | type</c> lines read by Generate
/// Excel's parser, written as RFC 4180 CSV in the separator, decimal mark, date form, quoting, line ends and encoding the receiver needs, stored as the
/// run's document. Nothing here holds a data value.
/// </summary>
public static class GenerateCsvStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const string DefaultFileName = "document";

    public const string QuoteNeeded = "needed";
    public const string QuoteAll = "all";
    public const string LineEndCrlf = "crlf";
    public const string LineEndLf = "lf";
    public const string EncodingUtf8 = "utf-8";
    public const string EncodingUtf8Bom = "utf-8-bom";
    public const string EncodingWindows1253 = "windows-1253";
    public const string EncodingLatin1 = "iso-8859-1";
    public const string FormulasKeep = "keep";
    public const string FormulasNeutralise = "neutralise";
    public const string DefaultDateFormat = "yyyy-mm-dd";

    public static readonly IReadOnlyDictionary<string, string> Separators = new Dictionary<string, string>
    {
        [","] = "Comma (,)",
        [";"] = "Semicolon (;)",
        ["tab"] = "Tab",
        ["|"] = "Pipe (|)",
    };

    public static readonly IReadOnlyDictionary<string, string> Decimals = new Dictionary<string, string>
    {
        ["."] = "Point (12.50)",
        [","] = "Comma (12,50)",
    };

    /// <summary>The date forms an author chooses from, with the .NET pattern each one stands for (separators quoted, so the culture never changes them).</summary>
    public static readonly IReadOnlyDictionary<string, string> DateFormats = new Dictionary<string, string>
    {
        [DefaultDateFormat] = "yyyy'-'MM'-'dd",
        ["dd/mm/yyyy"] = "dd'/'MM'/'yyyy",
        ["mm/dd/yyyy"] = "MM'/'dd'/'yyyy",
        ["dd.mm.yyyy"] = "dd'.'MM'.'yyyy",
        ["yyyymmdd"] = "yyyyMMdd",
    };

    public static readonly IReadOnlyDictionary<string, string> Quotes = new Dictionary<string, string>
    {
        [QuoteNeeded] = "Only when needed",
        [QuoteAll] = "Every field",
    };

    public static readonly IReadOnlyDictionary<string, string> LineEnds = new Dictionary<string, string>
    {
        [LineEndCrlf] = "CR LF (Windows, RFC 4180)",
        [LineEndLf] = "LF (Unix)",
    };

    public static readonly IReadOnlyDictionary<string, string> Encodings = new Dictionary<string, string>
    {
        [EncodingUtf8] = "UTF-8",
        [EncodingUtf8Bom] = "UTF-8 with byte-order mark (for Excel)",
        [EncodingWindows1253] = "Windows-1253 (Greek)",
        [EncodingLatin1] = "ISO-8859-1",
    };

    public static readonly IReadOnlyDictionary<string, string> FormulaOptions = new Dictionary<string, string>
    {
        [FormulasKeep] = "Keep values exactly as they are",
        [FormulasNeutralise] = "Neutralise (safe to open in a spreadsheet)",
    };

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string List(JsonElement config) => Text(config, "list").Trim();

    public static string Columns(JsonElement config) => Text(config, "columns");

    private static string Choice(JsonElement config, string name, string fallback) =>
        Text(config, name) is { Length: > 0 } value ? value : fallback;

    public static string SeparatorKey(JsonElement config) => Choice(config, "separator", ",");

    public static string DecimalKey(JsonElement config) => Choice(config, "decimal", ".");

    public static string DateFormatKey(JsonElement config) => Choice(config, "dateFormat", DefaultDateFormat);

    public static string QuoteKey(JsonElement config) => Choice(config, "quote", QuoteNeeded);

    public static string LineEndKey(JsonElement config) => Choice(config, "lineEnd", LineEndCrlf);

    public static string EncodingKey(JsonElement config) => Choice(config, "encoding", EncodingUtf8);

    public static string FormulasKey(JsonElement config) => Choice(config, "formulas", FormulasKeep);

    /// <summary>A header row unless the step says <c>header: false</c>.</summary>
    public static bool Header(JsonElement config) =>
        !(config.ValueKind == JsonValueKind.Object && config.TryGetProperty("header", out var v) && v.ValueKind == JsonValueKind.False);

    /// <summary>The step's settings as writer options; null with the field and the problem when one can't be used.</summary>
    public static (CsvOptions? Options, string? Field, string? Problem) Options(JsonElement config)
    {
        var separator = SeparatorKey(config);
        var decimalMark = DecimalKey(config);
        var dateFormat = DateFormatKey(config);
        var quote = QuoteKey(config);
        var lineEnd = LineEndKey(config);
        var encoding = EncodingKey(config);
        var formulas = FormulasKey(config);
        if (!Separators.ContainsKey(separator))
        {
            return (null, "separator", "Choose a separator: comma, semicolon, tab or pipe.");
        }

        if (!Decimals.ContainsKey(decimalMark))
        {
            return (null, "decimal", "Choose a decimal mark: point or comma.");
        }

        if (separator == "," && decimalMark == ",")
        {
            return (null, "decimal", "A comma can't be both the separator and the decimal mark: choose a semicolon separator, or a point as the decimal mark.");
        }

        if (!DateFormats.TryGetValue(dateFormat, out var datePattern))
        {
            return (null, "dateFormat", $"Choose a date form: {string.Join(", ", DateFormats.Keys)}.");
        }

        if (!Quotes.ContainsKey(quote))
        {
            return (null, "quote", "Choose when fields are quoted: only when needed, or every field.");
        }

        if (!LineEnds.ContainsKey(lineEnd))
        {
            return (null, "lineEnd", "Choose the line ends: CR LF or LF.");
        }

        if (!Encodings.ContainsKey(encoding))
        {
            return (null, "encoding", $"Choose an encoding: {string.Join(", ", Encodings.Keys)}.");
        }

        if (!FormulaOptions.ContainsKey(formulas))
        {
            return (null, "formulas", "Choose keep or neutralise.");
        }

        return (new CsvOptions(
            separator == "tab" ? '\t' : separator[0],
            decimalMark[0],
            datePattern,
            quote == QuoteAll,
            lineEnd == LineEndCrlf ? "\r\n" : "\n",
            encoding,
            formulas == FormulasNeutralise,
            Header(config)), null, null);
    }

    /// <summary>The problems that can be found without data: field and message. The shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Message)> Check(JsonElement config)
    {
        if (!DataPath.IsValid(List(config)))
        {
            yield return ("list", "Type the data path of the list, such as transactions or account.entries.");
        }

        var (columns, columnProblem) = ExcelRows.ParseColumns(Columns(config));
        if (columnProblem is not null)
        {
            yield return ("columns", columnProblem);
        }

        var (options, field, problem) = Options(config);
        if (options is null)
        {
            yield return (field!, problem!);
        }
        else if (columnProblem is null && CsvWriter.HeaderProblem(columns, options) is { } header)
        {
            yield return ("columns", header);
        }
    }
}

/// <summary>How a Generate CSV step writes its file.</summary>
public sealed record CsvOptions(char Separator, char DecimalMark, string DatePattern, bool QuoteAll, string LineEnd, string Encoding, bool NeutraliseFormulas, bool Header);

/// <summary>
/// Writes the rows of a Generate CSV step (ADR 0075). Numbers keep their own digits from the data (only the decimal mark changes), a missing or null value
/// is an empty field, a group or a list is refused, and a character the encoding can't hold is refused, never replaced. The file is encoded once, at the
/// end, so it is either complete or not made. No message here contains a data value.
/// </summary>
public static partial class CsvWriter
{
    public const int MaxRows = 100_000;
    public const long MaxFileBytes = 25L * 1024 * 1024;
    public const int MaxIssues = 20;

    /// <summary>The characters that make a spreadsheet read a field as a formula (OWASP's list).</summary>
    private static readonly char[] FormulaStarts = ['=', '+', '-', '@', '\t', '\r'];

    /// <summary>The result: the file, or the issues (code, message, field, row, column), never a value.</summary>
    public sealed record Rendered(byte[]? Bytes, IReadOnlyList<object> Issues, int Rows);

    /// <summary>The encoder of a setting, refusing what it can't hold.</summary>
    public static Encoding EncodingFor(string key) => key switch
    {
        GenerateCsvStep.EncodingWindows1253 => CodePagesEncodingProvider.Instance.GetEncoding(1253, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!,
        GenerateCsvStep.EncodingLatin1 => Encoding.GetEncoding(28591, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
    };

    /// <summary>A header the chosen encoding can't hold, found when the step is checked.</summary>
    public static string? HeaderProblem(IReadOnlyList<ExcelColumn> columns, CsvOptions options)
    {
        var encoding = EncodingFor(options.Encoding);
        foreach (var column in columns)
        {
            if (!CanEncode(encoding, column.Header))
            {
                return $"The header '{Short(column.Header)}' has a character {GenerateCsvStep.Encodings[options.Encoding]} can't hold.";
            }
        }

        return null;
    }

    public static Rendered Write(JsonElement data, string listPath, IReadOnlyList<ExcelColumn> columns, CsvOptions options, CancellationToken ct = default)
    {
        if (!DataPath.IsValid(listPath) || !DataPath.TryResolve(data, listPath, out var list))
        {
            return Fail(Issue("csv.list_missing", $"The data has no list at '{Short(listPath)}'.", listPath));
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            return Fail(Issue("csv.list_invalid", $"'{Short(listPath)}' is not a list.", listPath));
        }

        var count = list.GetArrayLength();
        if (count > MaxRows)
        {
            return Fail(Issue("csv.too_many_rows", $"The list has {count:N0} items; a file written by Verso holds at most {MaxRows:N0} rows.", listPath));
        }

        var encoding = EncodingFor(options.Encoding);
        var issues = new List<object>();
        var sb = new StringBuilder();
        if (options.Header)
        {
            AppendRow(sb, columns.Select(c => c.Header), options);
        }

        var number = 0;
        var fields = new string[columns.Count];
        foreach (var item in list.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            number++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                if (!Add(issues, Issue("csv.row_invalid", $"Item {number} of '{Short(listPath)}' is not an object with fields.", listPath, number)))
                {
                    break;
                }

                continue;
            }

            for (var c = 0; c < columns.Count; c++)
            {
                var column = columns[c];
                var (text, problem) = DataPath.TryResolve(item, column.Path, out var value) ? Field(value, column, options) : ("", null);
                if (problem is null && !CanEncode(encoding, text))
                {
                    problem = ("csv.character_invalid", $"the value has a character {GenerateCsvStep.Encodings[options.Encoding]} can't hold");
                }

                if (problem is { } p)
                {
                    if (!Add(issues, Issue(p.Code, $"Item {number}, column '{Short(column.Header)}' ({column.Path}): {p.Why}.", column.Path, number, column.Header)))
                    {
                        return new(null, issues, number);
                    }

                    text = "";
                }

                fields[c] = text;
            }

            AppendRow(sb, fields, options);
            if (sb.Length > MaxFileBytes)
            {
                // Every character is at least one byte, so the file is already too large.
                issues.Add(Issue("csv.too_large", $"The finished file is larger than {MaxFileBytes / (1024 * 1024)} MB.", listPath));
                return new(null, issues, number);
            }
        }

        if (issues.Count > 0)
        {
            return new(null, issues, number);
        }

        var body = encoding.GetBytes(sb.ToString());
        byte[] bytes = options.Encoding == GenerateCsvStep.EncodingUtf8Bom ? [0xEF, 0xBB, 0xBF, .. body] : body;
        return bytes.LongLength > MaxFileBytes
            ? new(null, [Issue("csv.too_large", $"The finished file is larger than {MaxFileBytes / (1024 * 1024)} MB.", listPath)], number)
            : new(bytes, [], number);
    }

    /// <summary>The text of one field, or the code and reason it can't be written.</summary>
    private static (string Text, (string Code, string Why)? Problem) Field(JsonElement value, ExcelColumn column, CsvOptions options)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                string? text;
                try
                {
                    text = value.GetString();
                }
                catch (InvalidOperationException)
                {
                    text = null; // an unpaired surrogate escaped in the data
                }

                if (text is null || HasForbiddenCharacter(text))
                {
                    return ("", ("csv.character_invalid", "the value has a control character or an unpaired surrogate that can't be written"));
                }

                switch (column.Type)
                {
                    case ExcelColumnType.Number:
                        var trimmed = text.Trim();
                        return NumberText().IsMatch(trimmed) && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
                            ? (WithDecimalMark(trimmed, options), null)
                            : ("", ("csv.value_invalid", "the value is not a number written as 1234.50"));
                    case ExcelColumnType.Date:
                        return DateText(text.Trim(), options) is { } date ? (date, null) : ("", ("csv.value_invalid", "the value is not a date written yyyy-mm-dd"));
                    default:
                        return (options.NeutraliseFormulas && text.Length > 0 && FormulaStarts.Contains(text[0]) ? "'" + text : text, null);
                }

            case JsonValueKind.Number:
                return column.Type switch
                {
                    ExcelColumnType.Date => ("", ("csv.value_invalid", "a number is not a date")),
                    ExcelColumnType.Text => (value.GetRawText(), null),
                    _ => (WithDecimalMark(value.GetRawText(), options), null),
                };

            case JsonValueKind.True or JsonValueKind.False:
                return column.Type is ExcelColumnType.Text or ExcelColumnType.Auto
                    ? (value.ValueKind == JsonValueKind.True ? "true" : "false", null)
                    : ("", ("csv.value_invalid", "true / false does not fit this column type"));

            default:
                return ("", ("csv.value_not_scalar", "the value is a group or a list, not a single value"));
        }
    }

    private static string WithDecimalMark(string number, CsvOptions options) =>
        options.DecimalMark == '.' ? number : number.Replace('.', options.DecimalMark);

    /// <summary><c>yyyy-mm-dd</c>, optionally <c>THH:mm[:ss]</c>, written in the step's date form with the time as it was given. No time-zone shift.</summary>
    private static string? DateText(string text, CsvOptions options)
    {
        var match = DateInput().Match(text);
        if (!match.Success)
        {
            return null;
        }

        if (!DateOnly.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        var result = date.ToString(options.DatePattern, CultureInfo.InvariantCulture);
        if (!match.Groups["time"].Success)
        {
            return result;
        }

        var time = match.Groups["time"].Value;
        return TimeOnly.TryParseExact(time, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? result + " " + time : null;
    }

    private static void AppendRow(StringBuilder sb, IEnumerable<string> fields, CsvOptions options)
    {
        var first = true;
        foreach (var field in fields)
        {
            if (!first)
            {
                sb.Append(options.Separator);
            }

            first = false;
            if (options.QuoteAll || field.IndexOfAny([options.Separator, '"', '\r', '\n']) >= 0)
            {
                sb.Append('"').Append(field.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                sb.Append(field);
            }
        }

        sb.Append(options.LineEnd);
    }

    /// <summary>NUL and the other control characters except tab, CR and LF, and unpaired surrogates.</summary>
    private static bool HasForbiddenCharacter(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c) || (char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanEncode(Encoding encoding, string text)
    {
        if (text.Length == 0 || encoding is UTF8Encoding)
        {
            return true; // UTF-8 holds every character; unpaired surrogates were refused before
        }

        try
        {
            encoding.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static Rendered Fail(object issue) => new(null, [issue], 0);

    /// <summary>False when the issue limit was reached: the caller stops.</summary>
    private static bool Add(List<object> issues, object issue)
    {
        if (issues.Count >= MaxIssues)
        {
            issues.Add(new { code = "csv.more_issues", message = $"More than {MaxIssues} values can't be written; only the first {MaxIssues} are listed.", field = "list" });
            return false;
        }

        issues.Add(issue);
        return true;
    }

    private static object Issue(string code, string message, string field, int? row = null, string? column = null) => new { code, message, field, row, column };

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberText();

    [GeneratedRegex(@"^(?<date>\d{4}-\d{2}-\d{2})(T(?<time>\d{2}:\d{2}(:\d{2})?))?$", RegexOptions.CultureInvariant)]
    private static partial Regex DateInput();
}
