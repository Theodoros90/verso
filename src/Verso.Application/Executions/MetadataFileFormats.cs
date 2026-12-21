using System.Text;
using System.Text.Json;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>
/// The file formats of the Write metadata file step (ADR 0046 addendum 1): XML (the original), JSON, CSV and plain text. Each format has its own template
/// field, named as the format. As for XML, filling a template in never lets a value change the file's structure: JSON values are escaped or written as
/// JSON, CSV values are quoted, plain-text values can't add a line. No message here contains a data value.
/// </summary>
public static partial class MetadataFileStep
{
    public const string FormatXml = "xml";
    public const string FormatJson = "json";
    public const string FormatCsv = "csv";
    public const string FormatText = "text";

    /// <summary>The longest template, whatever the format.</summary>
    public const int MaxTemplateLength = MaxXmlTemplateLength;

    public static readonly IReadOnlyDictionary<string, string> Formats = new Dictionary<string, string>
    {
        [FormatXml] = "XML",
        [FormatJson] = "JSON",
        [FormatCsv] = "CSV",
        [FormatText] = "Plain text",
    };

    public static readonly IReadOnlyDictionary<string, string> Separators = new Dictionary<string, string>
    {
        [","] = "Comma (,)",
        [";"] = "Semicolon (;)",
        ["tab"] = "Tab",
    };

    /// <summary>The endings a plain-text file may have: text, control and trigger files.</summary>
    public static readonly IReadOnlyList<string> TextExtensions = [".txt", ".ctl", ".dat", ".ok", ".done", ".trg"];

    /// <summary>The step's format; a step saved before formats existed has none and is XML.</summary>
    public static string Format(JsonElement config) => Text(config, "format") is { Length: > 0 } format ? format : FormatXml;

    /// <summary>The template of the step's format (its field is named as the format).</summary>
    public static string Template(JsonElement config) => Text(config, Format(config));

    public static char Separator(JsonElement config) => Text(config, "separator") switch
    {
        ";" => ';',
        "tab" => '\t',
        _ => ',',
    };

    public static string DefaultExtension(string format) => format switch
    {
        FormatJson => ".json",
        FormatCsv => ".csv",
        FormatText => ".txt",
        _ => ".xml",
    };

    public static bool HasAllowedExtension(string format, string name) => format == FormatText
        ? TextExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
        : name.EndsWith(DefaultExtension(format), StringComparison.OrdinalIgnoreCase);

    public static string ExtensionRule(string format) => format == FormatText
        ? $"The file name must end in {string.Join(", ", TextExtensions.Take(TextExtensions.Count - 1))} or {TextExtensions[^1]}."
        : $"The file name must end in {DefaultExtension(format)}.";

    /// <summary>The template of a format checked without any data. Null when it can be used.</summary>
    public static MetadataProblem? ValidateTemplate(string format, string? template, char separator) => format switch
    {
        FormatXml => ValidateTemplate(template),
        FormatJson => ValidateJson(template),
        FormatCsv => ValidateCsv(template, separator),
        FormatText => ValidateText(template),
        _ => new("metadata.format_invalid", "Choose the file format: XML, JSON, CSV or plain text."),
    };

    /// <summary>The finished file of a format for this run (see <see cref="Render(string, JsonElement, IReadOnlyDictionary{string, string})"/> for the issues).</summary>
    public static (byte[]? Bytes, IReadOnlyList<object> Issues) Render(string format, string template, char separator, JsonElement data, IReadOnlyDictionary<string, string> reserved)
    {
        if (format == FormatXml)
        {
            return Render(template, data, reserved);
        }

        var issues = new List<object>();
        string? text;
        MetadataProblem? problem;
        switch (format)
        {
            case FormatJson:
                (text, problem) = BuildJson(template, (path, inString) => Value(path, data, reserved, issues, inString ? ValueMode.JsonInString : ValueMode.JsonValue));
                if (problem is null && issues.Count == 0 && ParseJson(text!) is { } broken)
                {
                    problem = broken; // the design-time check makes this impossible; the defence if a template reached the Worker some other way
                }

                break;
            case FormatCsv:
                (text, problem) = BuildCsv(template, separator, path => Value(path, data, reserved, issues, ValueMode.Plain));
                break;
            case FormatText:
                (text, problem) = BuildText(template, path => Value(path, data, reserved, issues, ValueMode.SingleLine));
                break;
            default:
                throw new StepException("metadata.format_invalid", "The step's file format isn't one Verso writes.", retryable: false);
        }

        if (problem is not null)
        {
            throw new StepException(problem.Code, problem.Message, retryable: false);
        }

        if (issues.Count > 0)
        {
            return (null, issues);
        }

        var bytes = new UTF8Encoding(false).GetBytes(text!);
        return bytes.Length > MaxFileBytes
            ? (null, [Issue("metadata.too_large", $"The finished file is larger than {MaxFileBytes / 1024} KB.", format)])
            : (bytes, issues);
    }

    // ----- JSON -----

    private static MetadataProblem? ValidateJson(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return new("metadata.json_invalid", "Type the JSON of the file.");
        }

        if (template.Length > MaxTemplateLength)
        {
            return new("metadata.json_invalid", $"The JSON is at most {MaxTemplateLength / 1024} KB.");
        }

        // A piece standing as a value becomes a string holding the marker, a piece inside a string the marker itself: the marker in a property name is then caught.
        var (text, problem) = BuildJson(template, (_, inString) => inString ? Marker.ToString() : "\"" + Marker + "\"");
        return problem ?? ParseJson(text!, checkNames: true);
    }

    /// <summary>The template with each piece replaced by <paramref name="value"/>(path, inside a string). A null value leaves the piece out (the caller has an issue).</summary>
    private static (string? Text, MetadataProblem? Problem) BuildJson(string template, Func<string, bool, string?> value)
    {
        var text = template.Trim();
        var sb = new StringBuilder(text.Length);
        var inString = false;
        var escaped = false;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (inString && escaped)
            {
                escaped = false;
                sb.Append(c);
                i++;
                continue;
            }

            if (text.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                if (ReadPiece(text, i, "metadata.json_invalid", out var path, out var next) is { } bad)
                {
                    return (null, bad);
                }

                sb.Append(value(path, inString));
                i = next;
                continue;
            }

            // Outside a string "}}" is the end of two objects; inside one it is plain text. Neither needs a check.
            if (inString)
            {
                if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }

            sb.Append(c);
            i++;
        }

        return (sb.ToString(), null);
    }

    private static MetadataProblem? ParseJson(string json, bool checkNames = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = 64 });
            if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                return new("metadata.json_invalid", "The JSON must be an object { } or a list [ ].");
            }

            return checkNames && HasMarkerInName(doc.RootElement)
                ? new("metadata.token_not_allowed", "A {{ }} piece can't be a property name: use it as a value, or inside a text value.")
                : null;
        }
        catch (JsonException ex)
        {
            return new("metadata.json_invalid", $"The JSON isn't valid (line {(ex.LineNumber ?? 0) + 1}, position {(ex.BytePositionInLine ?? 0) + 1}). A {{{{ }}}} piece stands as a whole value or sits inside a text value in quotes.");
        }
    }

    private static bool HasMarkerInName(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(p => p.Name.Contains(Marker) || HasMarkerInName(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(HasMarkerInName),
        _ => false,
    };

    /// <summary>Text for inside a JSON string: quote, backslash and control characters escaped.</summary>
    internal static string EscapeJson(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ': sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture)); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    // ----- CSV -----

    private static MetadataProblem? ValidateCsv(string? template, char separator)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return new("metadata.csv_invalid", "Type the rows of the file.");
        }

        if (template.Length > MaxTemplateLength)
        {
            return new("metadata.csv_invalid", $"The CSV is at most {MaxTemplateLength / 1024} KB.");
        }

        return BuildCsv(template, separator, _ => "x").Problem;
    }

    /// <summary>
    /// The rows with each piece filled in (RFC 4180): a whole-field piece quoted when needed, a piece inside a quoted field with its quotes doubled; rows end
    /// in CR LF. A null value leaves the piece out (the caller has an issue).
    /// </summary>
    private static (string? Text, MetadataProblem? Problem) BuildCsv(string template, char separator, Func<string, string?> value)
    {
        var text = template.TrimEnd('\r', '\n'); // only blank lines at the end: a trailing separator or space is an empty or spaced last field
        var sb = new StringBuilder(text.Length + 16);
        var fieldStart = true;
        var inQuotes = false;
        var afterQuote = false;
        var row = 1;
        var i = 0;
        while (i < text.Length)
        {
            if (text.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                if (ReadPiece(text, i, "metadata.csv_invalid", out var path, out var next) is { } bad)
                {
                    return (null, bad);
                }

                if (inQuotes)
                {
                    sb.Append(value(path)?.Replace("\"", "\"\"", StringComparison.Ordinal));
                }
                else
                {
                    var wholeField = fieldStart && (next == text.Length || text[next] == separator || text[next] is '\r' or '\n');
                    if (!wholeField)
                    {
                        return (null, new("metadata.token_not_allowed", $"Row {row}: a {{{{ }}}} piece mixed with other text must be inside a quoted field, such as \"INV {{{{invoice.number}}}}\"."));
                    }

                    sb.Append(QuoteCsv(value(path), separator));
                }

                fieldStart = false;
                i = next;
                continue;
            }

            if (text.AsSpan(i).StartsWith("}}", StringComparison.Ordinal))
            {
                return (null, new("metadata.csv_invalid", $"Row {row}: a }}}} has no opening {{{{."));
            }

            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    sb.Append("\"\"");
                    i += 2;
                    continue;
                }

                if (c == '"')
                {
                    inQuotes = false;
                    afterQuote = true;
                }

                sb.Append(c);
                i++;
                continue;
            }

            if (c == separator)
            {
                sb.Append(c);
                fieldStart = true;
                afterQuote = false;
                i++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                i += c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                sb.Append("\r\n");
                fieldStart = true;
                afterQuote = false;
                row++;
                continue;
            }

            if (afterQuote)
            {
                return (null, new("metadata.csv_invalid", $"Row {row}: after a closing quote comes the separator or the end of the row."));
            }

            if (c == '"')
            {
                if (!fieldStart)
                {
                    return (null, new("metadata.csv_invalid", $"Row {row}: a quote inside a field that doesn't start with one. Put the whole field in quotes and double the quote."));
                }

                inQuotes = true;
            }

            sb.Append(c);
            fieldStart = false;
            i++;
        }

        if (inQuotes)
        {
            return (null, new("metadata.csv_invalid", $"Row {row}: a quoted field isn't closed."));
        }

        return (sb.Append("\r\n").ToString(), null);
    }

    private static string? QuoteCsv(string? value, char separator) =>
        value is null ? null
        : value.Contains(separator) || value.Contains('"') || value.Contains('\r') || value.Contains('\n') ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
        : value;

    // ----- Plain text -----

    private static MetadataProblem? ValidateText(string? template)
    {
        if (template is { Length: > MaxTemplateLength })
        {
            return new("metadata.text_invalid", $"The text is at most {MaxTemplateLength / 1024} KB.");
        }

        return BuildText(template ?? "", _ => "x").Problem;
    }

    /// <summary>The text exactly as typed with each piece replaced. Empty is allowed: a zero-byte trigger file.</summary>
    private static (string? Text, MetadataProblem? Problem) BuildText(string template, Func<string, string?> value)
    {
        var sb = new StringBuilder(template.Length);
        var i = 0;
        while (i < template.Length)
        {
            if (template.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                if (ReadPiece(template, i, "metadata.text_invalid", out var path, out var next) is { } bad)
                {
                    return (null, bad);
                }

                sb.Append(value(path));
                i = next;
                continue;
            }

            if (template.AsSpan(i).StartsWith("}}", StringComparison.Ordinal))
            {
                return (null, new("metadata.text_invalid", "A }} has no opening {{."));
            }

            sb.Append(template[i++]);
        }

        return (sb.ToString(), null);
    }

    // ----- Shared -----

    /// <summary>The piece starting at <paramref name="i"/>: closed, a valid data path, and a <c>verso.</c> name only when Verso fills it in.</summary>
    private static MetadataProblem? ReadPiece(string text, int i, string code, out string path, out int next)
    {
        path = "";
        next = i;
        var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
        if (close < 0)
        {
            return new(code, "A {{ has no closing }}.");
        }

        path = text[(i + 2)..close].Trim();
        next = close + 2;
        if (!DataPath.IsValid(path))
        {
            return new(code, "A piece inside {{ }} isn't a valid data path (such as invoice.number).");
        }

        return path.StartsWith("verso.", StringComparison.Ordinal) && !ReservedNames.Contains(path)
            ? new("metadata.reserved_unknown", $"'{Short(path)}' isn't a value Verso fills in. Choose one from the list.")
            : null;
    }

    private static readonly HashSet<string> NumericReserved = new(StringComparer.Ordinal) { "verso.document.sizeBytes", "verso.workflowVersion" };

    /// <summary>How a piece's value is written.</summary>
    private enum ValueMode
    {
        /// <summary>The plain text (CSV; the caller quotes it).</summary>
        Plain,

        /// <summary>The plain text, refused when it has a line break (plain-text files).</summary>
        SingleLine,

        /// <summary>Escaped for inside a JSON string; plain values only.</summary>
        JsonInString,

        /// <summary>A whole JSON value: a string quoted, a number or true/false as it is, a group or a list as its JSON.</summary>
        JsonValue,
    }

    /// <summary>The text of one piece for this run, or null with an issue added (never the value).</summary>
    private static string? Value(string path, JsonElement data, IReadOnlyDictionary<string, string> reserved, List<object> issues, ValueMode mode)
    {
        string? text;
        string? raw = null;
        if (path.StartsWith("verso.", StringComparison.Ordinal))
        {
            if (!reserved.TryGetValue(path, out text))
            {
                if (path.StartsWith("verso.document.", StringComparison.Ordinal))
                {
                    throw new StepException("metadata.no_document", "The file uses a value of the run's document, but there is no generated document: put a Generate PDF, Generate DOCX, Generate HTML email or Combine PDFs step before Write metadata file on this path.", retryable: false);
                }

                issues.Add(Issue("metadata.value_missing", $"'{Short(path)}' has no value.", path));
                return null;
            }

            if (NumericReserved.Contains(path))
            {
                raw = text;
            }
        }
        else
        {
            if (!DataPath.TryResolve(data, path, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                issues.Add(Issue("metadata.value_missing", $"The file needs a value, but '{Short(path)}' is missing or null in the data.", path));
                return null;
            }

            text = ApiFetchStep.ScalarText(element);
            if (text is null)
            {
                if (mode == ValueMode.JsonValue && element.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    return element.GetRawText();
                }

                issues.Add(Issue("metadata.value_invalid", $"'{Short(path)}' holds {(element.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be written here.", path));
                return null;
            }

            if (element.ValueKind is not JsonValueKind.String)
            {
                raw = element.ValueKind == JsonValueKind.Number ? element.GetRawText() : text;
            }
        }

        if (HasInvalidXmlCharacter(text))
        {
            issues.Add(Issue("metadata.character_invalid", $"'{Short(path)}' has a character that can't be written (a control character).", path));
            return null;
        }

        if (mode == ValueMode.SingleLine && (text.Contains('\r') || text.Contains('\n')))
        {
            issues.Add(Issue("metadata.character_invalid", $"'{Short(path)}' has a line break, which a plain-text file can't hold in a value.", path));
            return null;
        }

        return mode switch
        {
            ValueMode.JsonInString => EscapeJson(text),
            ValueMode.JsonValue => raw ?? "\"" + EscapeJson(text) + "\"",
            _ => text,
        };
    }
}
