using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>A reason a text template can't be used. <see cref="Code"/> is stable (<c>text.*</c>); the message never contains a data value.</summary>
public sealed record TextTemplateProblem(string Code, string Message);

/// <summary>
/// Settings and rules of the Generate text step (ADR 0076): a plain text file from the author's template, with whole-line <c>each</c> / <c>if</c> blocks,
/// fixed-width filters and the receiver's line ends and encoding, stored as the run's document. Nothing here holds a data value.
/// </summary>
public static class GenerateTextStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const int MaxTemplateLength = 64 * 1024;
    public const int MaxRecordLength = 4_000;
    public const string DefaultFileName = "document";

    public const string LineEndCrlf = "crlf";
    public const string LineEndLf = "lf";
    public const string LineEndNone = "none";
    public const string OverflowRefuse = "refuse";
    public const string OverflowCut = "cut";
    public const string EncodingUtf8 = "utf-8";
    public const string EncodingUtf8Bom = "utf-8-bom";

    /// <summary>The endings a file may have; any other name gets <c>.txt</c>.</summary>
    public static readonly IReadOnlyList<string> Extensions = [".txt", ".dat", ".prn"];

    public static readonly IReadOnlyDictionary<string, string> LineEnds = new Dictionary<string, string>
    {
        [LineEndCrlf] = "CR LF (Windows)",
        [LineEndLf] = "LF (Unix)",
        [LineEndNone] = "None (fixed-length records, needs a record length)",
    };

    public static readonly IReadOnlyDictionary<string, string> Encodings = new Dictionary<string, string>
    {
        [EncodingUtf8] = "UTF-8",
        [EncodingUtf8Bom] = "UTF-8 with byte-order mark",
        ["windows-1253"] = "Windows-1253 (Greek)",
        ["iso-8859-1"] = "ISO-8859-1",
        ["ibm037"] = "IBM037 (EBCDIC, US / international)",
        ["ibm875"] = "IBM875 (EBCDIC, Greek)",
    };

    private static readonly Dictionary<string, int> CodePages = new()
    {
        ["windows-1253"] = 1253,
        ["iso-8859-1"] = 28591,
        ["ibm037"] = 37,
        ["ibm875"] = 875,
    };

    public static readonly IReadOnlyDictionary<string, string> Overflows = new Dictionary<string, string>
    {
        [OverflowRefuse] = "Stop the step",
        [OverflowCut] = "Cut text to its width (numbers are never cut)",
    };

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string Template(JsonElement config) => Text(config, "text");

    public static string LineEndKey(JsonElement config) => Text(config, "lineEnd") is { Length: > 0 } v ? v : LineEndCrlf;

    public static string EncodingKey(JsonElement config) => Text(config, "encoding") is { Length: > 0 } v ? v : EncodingUtf8;

    public static bool Cut(JsonElement config) => Text(config, "overflow") == OverflowCut;

    /// <summary>The record length, or null when none is set; 0 when the setting isn't a number from 1 to 4,000.</summary>
    public static int? RecordLength(JsonElement config)
    {
        var text = Text(config, "recordLength").Trim();
        if (text.Length == 0)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxRecordLength ? n : 0;
    }

    /// <summary>The encoder of a setting, refusing what it can't hold; null for an unknown setting.</summary>
    public static Encoding? EncodingFor(string key) => key switch
    {
        EncodingUtf8 or EncodingUtf8Bom => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
        _ when CodePages.TryGetValue(key, out var page) => page == 28591
            ? Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            : CodePagesEncodingProvider.Instance.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        _ => null,
    };

    /// <summary>The file's ending: the one the name has when it is allowed, else <c>.txt</c>.</summary>
    public static string ExtensionOf(string name) =>
        Extensions.FirstOrDefault(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ?? ".txt";

    /// <summary>The problems that can be found without data: field, code and message. The shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Code, string Message)> Check(JsonElement config)
    {
        var (template, problem) = TextDocumentTemplate.Parse(Template(config));
        if (problem is not null)
        {
            yield return ("text", problem.Code, problem.Message);
        }

        var lineEnd = LineEndKey(config);
        if (!LineEnds.ContainsKey(lineEnd))
        {
            yield return ("lineEnd", "config.invalid", "Choose the line ends: CR LF, LF or none.");
        }

        var recordLength = RecordLength(config);
        if (recordLength == 0)
        {
            yield return ("recordLength", "config.invalid", $"The record length is a whole number from 1 to {MaxRecordLength:N0}, or empty.");
        }
        else if (lineEnd == LineEndNone && recordLength is null)
        {
            yield return ("recordLength", "config.invalid", "Without line ends, every record must have the same length: set the record length.");
        }

        var encoding = EncodingFor(EncodingKey(config));
        if (encoding is null)
        {
            yield return ("encoding", "config.invalid", $"Choose an encoding: {string.Join(", ", Encodings.Keys)}.");
        }
        else if (template?.LiteralLineThatCannotBeEncoded(encoding) is { } line)
        {
            yield return ("text", "config.invalid", $"Line {line} of the template has a character {Encodings[EncodingKey(config)]} can't hold.");
        }

        if (Text(config, "overflow") is { Length: > 0 } overflow && !Overflows.ContainsKey(overflow))
        {
            yield return ("overflow", "config.invalid", "Choose what happens to a value longer than its width: stop the step, or cut text.");
        }
    }
}

/// <summary>
/// The template of a Generate text step (ADR 0076), parsed once and filled per run. Lines are written as typed with their <c>{{path | filter}}</c> pieces
/// filled in; block lines (<c>{{#each list as p}}</c>, <c>{{/each}}</c>, <c>{{#if path}}</c>, <c>{{else}}</c>, <c>{{/if}}</c>), each alone on its line,
/// repeat or leave out whole lines and are never written. A value can't add a line: line breaks and control characters in values are refused. No message
/// here contains a data value.
/// </summary>
public sealed partial class TextDocumentTemplate
{
    public const int MaxNesting = 3;
    public const int MaxBlocks = 20;
    public const int MaxItems = 100_000;
    public const long MaxFileBytes = 25L * 1024 * 1024;
    public const int MaxIssues = 20;
    public const int MaxWidth = 4_000;
    public const string DefaultItemName = "item";
    public const string Position = XmlDocumentTemplate.Position;

    /// <summary>The values Verso fills in under <c>verso.</c>, as in Generate XML and Generate JSON.</summary>
    public static IReadOnlyList<string> ReservedNames => XmlDocumentTemplate.ReservedNames;

    /// <summary>The date forms of <c>date:FORM</c>, with the .NET pattern each stands for (separators quoted, so the culture never changes them).</summary>
    public static readonly IReadOnlyDictionary<string, string> DateForms = new Dictionary<string, string>
    {
        ["yyyymmdd"] = "yyyyMMdd",
        ["yyyy-mm-dd"] = "yyyy'-'MM'-'dd",
        ["dd/mm/yyyy"] = "dd'/'MM'/'yyyy",
        ["mm/dd/yyyy"] = "MM'/'dd'/'yyyy",
        ["dd.mm.yyyy"] = "dd'.'MM'.'yyyy",
        ["ddmmyy"] = "ddMMyy",
        ["yymmdd"] = "yyMMdd",
    };

    /// <summary>The filters this step adds to the template designer's (<see cref="Filters.Names"/>); the ones after a colon take an argument.</summary>
    public static readonly IReadOnlyList<string> FixedFilters = ["date:FORM", "decimals:N", "implied:N", "left:N", "right:N", "center:N", "zeros:N", "count", "sum:field"];

    private abstract record Node(int Line);

    private sealed record LineNode(int Line, IReadOnlyList<Part> Parts) : Node(Line);

    private sealed record EachNode(int Line, string List, string As, IReadOnlyList<Node> Body) : Node(Line);

    private sealed record IfNode(int Line, string Path, IReadOnlyList<Node> Then, IReadOnlyList<Node> Else) : Node(Line);

    private sealed record Part(string? Literal, string? Path, IReadOnlyList<Filter> Filters);

    private sealed record Filter(string Name, string? Argument, int Number);

    private readonly IReadOnlyList<Node> _nodes;

    private TextDocumentTemplate(IReadOnlyList<Node> nodes) => _nodes = nodes;

    // ----- Parsing -----

    private sealed class TemplateError(string code, string message) : Exception(message)
    {
        public TextTemplateProblem Problem { get; } = new(code, message);
    }

    private sealed class Frame(string kind, int line, string? itemName)
    {
        public string Kind { get; } = kind;

        public int Line { get; } = line;

        public string? ItemName { get; } = itemName;

        public string? Path { get; init; }

        public List<Node> Body { get; } = [];

        public List<Node>? Else { get; set; }

        public List<Node> Current => Else ?? Body;
    }

    /// <summary>The template checked without data: blocks balanced and alone on their lines, pieces with valid paths, filters and arguments.</summary>
    public static (TextDocumentTemplate? Template, TextTemplateProblem? Problem) Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Trim().Length == 0)
        {
            return (null, new("text.template_invalid", "Type the text of the document."));
        }

        if (text.Length > GenerateTextStep.MaxTemplateLength)
        {
            return (null, new("text.template_invalid", $"The template is at most {GenerateTextStep.MaxTemplateLength / 1024} KB."));
        }

        try
        {
            return (new TextDocumentTemplate(Build(text)), null);
        }
        catch (TemplateError error)
        {
            return (null, error.Problem);
        }
    }

    private static List<Node> Build(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0)
        {
            lines = lines[..^1]; // a final line end ends the last line; it doesn't start another
        }

        var root = new Frame("root", 0, null);
        var stack = new List<Frame> { root };
        var blocks = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var number = i + 1;
            var line = lines[i];
            var trimmed = line.Trim();
            if (EachLine().Match(trimmed) is { Success: true } each)
            {
                var path = each.Groups["path"].Value;
                var name = each.Groups["as"].Success ? each.Groups["as"].Value : DefaultItemName;
                CheckBlockPath(path, number);
                var names = stack.Where(f => f.ItemName is not null).Select(f => f.ItemName!).ToList();
                if (name == "verso" || names.Contains(name, StringComparer.Ordinal))
                {
                    throw new TemplateError("text.block_invalid", $"Line {number}: '{name}' {(name == "verso" ? "is kept for Verso's own values" : "already names the item of an outer each")}. Choose another name after 'as'.");
                }

                if (names.Count >= MaxNesting)
                {
                    throw new TemplateError("text.block_invalid", $"Line {number}: each blocks can be nested at most {MaxNesting} deep.");
                }

                Count(ref blocks, number);
                stack.Add(new Frame("each", number, name) { Path = path });
                continue;
            }

            if (IfLine().Match(trimmed) is { Success: true } condition)
            {
                CheckBlockPath(condition.Groups["path"].Value, number);
                Count(ref blocks, number);
                stack.Add(new Frame("if", number, null) { Path = condition.Groups["path"].Value });
                continue;
            }

            if (trimmed == "{{else}}")
            {
                var top = stack[^1];
                if (top.Kind != "if" || top.Else is not null)
                {
                    throw new TemplateError("text.block_invalid", $"Line {number}: {{{{else}}}} belongs inside an {{{{#if}}}} block, once.");
                }

                top.Else = [];
                continue;
            }

            if (trimmed is "{{/each}}" or "{{/if}}")
            {
                var kind = trimmed == "{{/each}}" ? "each" : "if";
                var top = stack[^1];
                if (top.Kind != kind)
                {
                    throw new TemplateError(
                        "text.block_invalid",
                        top.Kind == "root"
                            ? $"Line {number}: {trimmed} has no {{{{#{kind}}}}} to close."
                            : $"Line {number}: {trimmed} closes the {{{{#{top.Kind}}}}} of line {top.Line}; close blocks in the order they were opened.");
                }

                stack.RemoveAt(stack.Count - 1);
                stack[^1].Current.Add(kind == "each"
                    ? new EachNode(top.Line, top.Path!, top.ItemName!, top.Body)
                    : new IfNode(top.Line, top.Path!, top.Body, top.Else ?? []));
                continue;
            }

            if (BlockLike().IsMatch(line))
            {
                throw new TemplateError("text.block_invalid", $"Line {number}: a block line ({{{{#each …}}}}, {{{{#if …}}}}, {{{{else}}}}, {{{{/each}}}}, {{{{/if}}}}) stands alone on its line, written exactly so.");
            }

            var scopes = stack.Where(f => f.ItemName is not null).Select(f => f.ItemName!).ToList();
            stack[^1].Current.Add(new LineNode(number, Parts(line, number, scopes)));
        }

        if (stack.Count > 1)
        {
            throw new TemplateError("text.block_invalid", $"Line {stack[^1].Line}: this {{{{#{stack[^1].Kind}}}}} is never closed with {{{{/{stack[^1].Kind}}}}}.");
        }

        return root.Body;
    }

    private static void Count(ref int blocks, int line)
    {
        if (++blocks > MaxBlocks)
        {
            throw new TemplateError("text.block_invalid", $"Line {line}: a template has at most {MaxBlocks} each and if blocks.");
        }
    }

    private static void CheckBlockPath(string path, int line)
    {
        if (!DataPath.IsValid(path) || path.StartsWith("verso.", StringComparison.Ordinal))
        {
            throw new TemplateError("text.block_invalid", $"Line {line}: a block needs a data path, such as payments or invoice.lines.");
        }
    }

    private static List<Part> Parts(string line, int number, List<string> scopes)
    {
        var parts = new List<Part>();
        var literal = new StringBuilder();
        var i = 0;
        while (i < line.Length)
        {
            if (!line.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                literal.Append(line[i++]);
                continue;
            }

            var close = line.IndexOf("}}", i + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                throw new TemplateError("text.template_invalid", $"Line {number}: a {{{{ has no closing }}}}.");
            }

            if (literal.Length > 0)
            {
                parts.Add(new Part(literal.ToString(), null, []));
                literal.Clear();
            }

            parts.Add(Piece(line[(i + 2)..close], number, scopes));
            i = close + 2;
        }

        if (literal.Length > 0)
        {
            parts.Add(new Part(literal.ToString(), null, []));
        }

        return parts;
    }

    private static Part Piece(string inside, int line, List<string> scopes)
    {
        var pieces = inside.Split('|');
        var path = pieces[0].Trim();
        if (!DataPath.IsValid(path))
        {
            throw new TemplateError("text.template_invalid", $"Line {line}: a piece inside {{{{ }}}} needs a valid data path (such as invoice.number), then filters after |.");
        }

        if (path.StartsWith("verso.", StringComparison.Ordinal))
        {
            if (!ReservedNames.Contains(path))
            {
                throw new TemplateError("text.reserved_unknown", $"Line {line}: '{Short(path)}' isn't a value Verso fills in. Choose one from the list.");
            }

            if (path == Position && scopes.Count == 0)
            {
                throw new TemplateError("text.reserved_unknown", $"Line {line}: {Position} can only be used inside an each block.");
            }
        }

        var filters = new List<Filter>();
        for (var f = 1; f < pieces.Length; f++)
        {
            var raw = pieces[f].Trim();
            var colon = raw.IndexOf(':', StringComparison.Ordinal);
            var name = (colon < 0 ? raw : raw[..colon]).Trim();
            var argument = colon < 0 ? null : raw[(colon + 1)..].Trim();
            filters.Add(CheckFilter(name, argument, line));
        }

        return new Part(null, path, filters);
    }

    private static Filter CheckFilter(string name, string? argument, int line)
    {
        TemplateError Bad(string why) => new("text.filter_invalid", $"Line {line}: {name} {why}.");

        switch (name)
        {
            case "left" or "right" or "center" or "zeros":
                return new Filter(name, argument, Whole(argument, 1, MaxWidth) ?? throw Bad($"needs a width from 1 to {MaxWidth:N0}, such as {name}:10"));
            case "decimals" or "implied":
                return new Filter(name, argument, Whole(argument, 0, 9) ?? throw Bad($"needs a number of decimals from 0 to 9, such as {name}:2"));
            case "sum":
                return argument is { Length: > 0 } && DataPath.IsValid(argument) ? new Filter(name, argument, 0) : throw Bad("needs the field to add up in each item, such as sum:amount");
            case "count":
                return argument is null ? new Filter(name, null, 0) : throw Bad("takes no argument");
            case "date" when argument is not null:
                return DateForms.ContainsKey(argument) ? new Filter(name, argument, 0) : throw Bad($"needs one of {string.Join(", ", DateForms.Keys)}");
            case var known when Filters.IsKnown(known):
                return argument is null ? new Filter(name, null, 0) : throw Bad("takes no argument");
            default:
                throw new TemplateError(
                    "text.filter_unknown",
                    $"Line {line}: '{Short(name)}' isn't a filter. Use {string.Join(", ", Filters.Names)} or {string.Join(", ", FixedFilters)}.");
        }
    }

    private static int? Whole(string? text, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : null;

    /// <summary>The first line whose literal text <paramref name="encoding"/> can't hold, or null.</summary>
    public int? LiteralLineThatCannotBeEncoded(Encoding encoding)
    {
        foreach (var node in Flatten(_nodes))
        {
            if (node is LineNode line && line.Parts.Any(p => p.Literal is { } literal && !CanEncode(encoding, literal)))
            {
                return line.Line;
            }
        }

        return null;
    }

    private static IEnumerable<Node> Flatten(IEnumerable<Node> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            var children = node switch
            {
                EachNode each => each.Body,
                IfNode condition => condition.Then.Concat(condition.Else),
                _ => [],
            };
            foreach (var child in Flatten(children))
            {
                yield return child;
            }
        }
    }

    // ----- Writing -----

    /// <summary>How the file is written.</summary>
    public sealed record Options(string LineEnd, int? RecordLength, Encoding Encoding, bool ByteOrderMark, bool Cut, FormatOptions Formats);

    /// <summary>The result: the file, or the issues (code, message, field, line, items), never a value.</summary>
    public sealed record Rendered(byte[]? Bytes, IReadOnlyList<object> Issues, int Lines, int Repeated);

    private sealed class Stop : Exception;

    private sealed record Scope(string Name, JsonElement Item, int Position, string List);

    public Rendered Render(JsonElement data, IReadOnlyDictionary<string, string> reserved, Options options, CancellationToken ct = default)
    {
        var writer = new Writer(data, reserved, options, ct);
        try
        {
            writer.Nodes(_nodes, []);
        }
        catch (Stop)
        {
            // An issue limit was reached; the issues say which.
        }

        if (writer.Issues.Count > 0)
        {
            return new(null, writer.Issues, writer.Lines, writer.Repeated);
        }

        var body = options.Encoding.GetBytes(writer.Text.ToString());
        byte[] bytes = options.ByteOrderMark ? [0xEF, 0xBB, 0xBF, .. body] : body;
        return bytes.LongLength > MaxFileBytes
            ? new(null, [Issue("text.too_large", $"The finished file is larger than {MaxFileBytes / (1024 * 1024)} MB.", "text", 0, [])], writer.Lines, writer.Repeated)
            : new(bytes, [], writer.Lines, writer.Repeated);
    }

    private sealed class Writer(JsonElement data, IReadOnlyDictionary<string, string> reserved, Options options, CancellationToken ct)
    {
        public List<object> Issues { get; } = [];

        public StringBuilder Text { get; } = new();

        public int Lines { get; private set; }

        public int Repeated { get; private set; }

        public void Nodes(IReadOnlyList<Node> nodes, List<Scope> scopes)
        {
            foreach (var node in nodes)
            {
                ct.ThrowIfCancellationRequested();
                switch (node)
                {
                    case LineNode line:
                        Line(line, scopes);
                        break;
                    case IfNode condition:
                        Nodes(IsFilled(condition.Path, scopes) ? condition.Then : condition.Else, scopes);
                        break;
                    case EachNode each:
                        Each(each, scopes);
                        break;
                }
            }
        }

        private void Each(EachNode each, List<Scope> scopes)
        {
            if (!TryResolve(each.List, scopes, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                Add(Issue(
                    "text.list_invalid",
                    list.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? $"Line {each.Line}: the lines repeat for each item of '{Short(each.List)}', but it is missing or null in the data{Where(scopes)}."
                        : $"Line {each.Line}: the lines repeat for each item of '{Short(each.List)}', but it isn't a list{Where(scopes)}.",
                    each.List, each.Line, scopes));
                return;
            }

            var position = 0;
            foreach (var item in list.EnumerateArray())
            {
                position++;
                if (++Repeated > MaxItems)
                {
                    Issues.Add(Issue("text.too_many_items", $"The file would repeat lines for more than {MaxItems:N0} items.", each.List, each.Line, scopes));
                    throw new Stop();
                }

                Nodes(each.Body, [.. scopes, new Scope(each.As, item, position, each.List)]);
            }
        }

        private void Line(LineNode line, List<Scope> scopes)
        {
            var text = new StringBuilder();
            var failed = false;
            foreach (var part in line.Parts)
            {
                if (part.Literal is { } literal)
                {
                    text.Append(literal);
                    continue;
                }

                if (Value(part, line.Line, scopes) is { } value)
                {
                    text.Append(value);
                }
                else
                {
                    failed = true;
                }
            }

            Lines++;
            if (failed)
            {
                return;
            }

            var written = text.ToString();
            if (options.RecordLength is { } length && written.EnumerateRunes().Count() != length)
            {
                Add(Issue("text.record_length", $"Line {line.Line}{Where(scopes)}: the line is {written.EnumerateRunes().Count():N0} characters long, not the record length {length:N0}.", "text", line.Line, scopes));
                return;
            }

            if (!CanEncode(options.Encoding, written))
            {
                Add(Issue("text.character_invalid", $"Line {line.Line}{Where(scopes)}: the line has a character the chosen encoding can't hold.", "text", line.Line, scopes));
                return;
            }

            Text.Append(written);
            if (options.LineEnd.Length > 0)
            {
                Text.Append(options.LineEnd);
            }

            if (Text.Length > MaxFileBytes)
            {
                // Every character is at least one byte, so the file is already too large.
                Issues.Add(Issue("text.too_large", $"The finished file is larger than {MaxFileBytes / (1024 * 1024)} MB.", "text", line.Line, scopes));
                throw new Stop();
            }
        }

        /// <summary>A value as the filters make it: JSON from the data, or text, or a number (which is never cut).</summary>
        private readonly record struct Held(JsonElement Json, string? Text, decimal? Number, bool IsNumber);

        private string? Value(Part part, int line, List<Scope> scopes)
        {
            var path = part.Path!;
            void Fault(string code, string why) => Report(code, $"Line {line}{Where(scopes)}, '{Short(path)}': {why}.", path, line, scopes);

            Held value;
            if (path.StartsWith("verso.", StringComparison.Ordinal))
            {
                if (path == Position)
                {
                    value = new(default, null, scopes[^1].Position, true);
                }
                else if (reserved.GetValueOrDefault(path) is { } text)
                {
                    value = path == "verso.workflowVersion" ? new(default, null, decimal.Parse(text, CultureInfo.InvariantCulture), true) : new(default, text, null, false);
                }
                else
                {
                    Fault("text.value_missing", "Verso has no value for it");
                    return null;
                }
            }
            else if (!TryResolve(path, scopes, out var json) || json.ValueKind == JsonValueKind.Null)
            {
                Fault("text.value_missing", "it is missing or null in the data. Use {{#if …}} for a line that is only sometimes there");
                return null;
            }
            else
            {
                value = new(json, null, null, json.ValueKind == JsonValueKind.Number);
            }

            foreach (var filter in part.Filters)
            {
                var (next, why) = Apply(filter, value);
                if (next is null)
                {
                    Fault(why!.Value.Code, why.Value.Why);
                    return null;
                }

                value = next.Value;
            }

            var result = Final(value);
            if (result is null)
            {
                Fault("text.value_not_scalar", value.Json.ValueKind == JsonValueKind.Array
                    ? "it holds a list; repeat lines for it with {{#each …}}, or write | count"
                    : "it holds a group of fields; write one of its fields");
                return null;
            }

            if (HasForbiddenCharacter(result))
            {
                Fault("text.character_invalid", "the value has a line break, a control character or an unpaired surrogate, which can't be written");
                return null;
            }

            return result;
        }

        private static string? Final(Held value) =>
            value.Text ?? (value.Number is { } n ? NumberText(n) : ScalarText(value.Json));

        private (Held? Value, (string Code, string Why)? Why) Apply(Filter filter, Held value)
        {
            (Held?, (string, string)?) Bad(string why, string code = "text.value_invalid") => (null, (code, $"{filter.Name} {why}"));

            switch (filter.Name)
            {
                case "count":
                    return value.Json.ValueKind == JsonValueKind.Array && value.Text is null
                        ? (new Held(default, null, value.Json.GetArrayLength(), true), null)
                        : Bad("needs a list");
                case "sum":
                {
                    if (value.Json.ValueKind != JsonValueKind.Array || value.Text is not null)
                    {
                        return Bad("needs a list");
                    }

                    var total = 0m;
                    var n = 0;
                    foreach (var item in value.Json.EnumerateArray())
                    {
                        n++;
                        if (!DataPath.TryResolve(item, filter.Argument!, out var field) || NumberOf(new Held(field, null, null, false)) is not { } amount)
                        {
                            return Bad($"needs a number at '{Short(filter.Argument!)}' in every item; item {n} has none");
                        }

                        try
                        {
                            total += amount;
                        }
                        catch (OverflowException)
                        {
                            return Bad("gives a total too large to write");
                        }
                    }

                    return (new Held(default, null, total, true), null);
                }

                case "decimals" or "implied":
                {
                    if (NumberOf(value) is not { } number)
                    {
                        return Bad("needs a number written as 1234.50");
                    }

                    if (Scale(number) > filter.Number)
                    {
                        return Bad($"would have to round: the number has more than {filter.Number} decimals (round it in an earlier step)");
                    }

                    if (filter.Name == "decimals")
                    {
                        return (new Held(default, number.ToString("F" + filter.Number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture), null, true), null);
                    }

                    try
                    {
                        var whole = decimal.Truncate(number * Pow10(filter.Number));
                        return (new Held(default, whole.ToString("F0", CultureInfo.InvariantCulture), null, true), null);
                    }
                    catch (OverflowException)
                    {
                        return Bad("gives a number too large to write");
                    }
                }

                case "zeros":
                {
                    var text = value.IsNumber ? Final(value) : null;
                    if (text is null || !Digits().IsMatch(text))
                    {
                        return Bad("needs a number");
                    }

                    var negative = text.StartsWith('-');
                    var digits = negative ? text[1..] : text;
                    var padded = (negative ? "-" : "") + digits.PadLeft(filter.Number - (negative ? 1 : 0), '0');
                    return padded.Length > filter.Number
                        ? (null, ("text.value_too_long", $"zeros:{filter.Number} can't hold the number: it is longer than its width (numbers are never cut)"))
                        : (new Held(default, padded, null, true), null);
                }

                case "left" or "right" or "center":
                {
                    if (Final(value) is not { } text)
                    {
                        return Bad("needs a single value");
                    }

                    var runes = text.EnumerateRunes().ToList();
                    if (runes.Count > filter.Number)
                    {
                        if (value.IsNumber || !options.Cut)
                        {
                            return (null, ("text.value_too_long", $"{filter.Name}:{filter.Number}: the value is longer than its width{(value.IsNumber ? " (numbers are never cut)" : "")}"));
                        }

                        text = string.Concat(runes.Take(filter.Number).Select(r => r.ToString()));
                        runes = [.. runes.Take(filter.Number)];
                    }

                    var space = filter.Number - runes.Count;
                    var before = filter.Name switch { "right" => space, "center" => space / 2, _ => 0 };
                    return (new Held(default, new string(' ', before) + text + new string(' ', space - before), null, value.IsNumber), null);
                }

                case "date" when filter.Argument is not null:
                {
                    var text = Final(value);
                    return text is not null && DateOnly.TryParseExact(text.Length >= 10 ? text[..10] : text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                        && (text.Length == 10 || text[10] is 'T' or ' ')
                        ? (new Held(default, date.ToString(DateForms[filter.Argument], CultureInfo.InvariantCulture), null, false), null)
                        : Bad("needs a date written yyyy-mm-dd");
                }

                default:
                {
                    // The template designer's filters, in the workflow version's format set.
                    var json = value.Text is { } t ? JsonSerializer.SerializeToElement(t) : value.Number is { } n ? JsonSerializer.SerializeToElement(n) : value.Json;
                    return Filters.TryApply(filter.Name, json, out var result, options.Formats)
                        ? (new Held(default, result, null, false), null)
                        : Bad("doesn't suit the value");
                }
            }
        }

        private static decimal? NumberOf(Held value)
        {
            if (value.Number is { } n)
            {
                return n;
            }

            if (value.Text is { } text)
            {
                return InvariantNumber().IsMatch(text.Trim()) && decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            }

            return value.Json.ValueKind switch
            {
                JsonValueKind.Number => value.Json.TryGetDecimal(out var d) ? d : null,
                JsonValueKind.String => InvariantNumber().IsMatch(value.Json.GetString()!.Trim())
                    && decimal.TryParse(value.Json.GetString()!.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) ? s : null,
                _ => null,
            };
        }

        private bool IsFilled(string path, List<Scope> scopes) =>
            TryResolve(path, scopes, out var value) && value.ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.String => value.GetString()!.Length > 0,
                JsonValueKind.Array => value.GetArrayLength() > 0,
                _ => true,
            };

        /// <summary>A path whose first name is an item of an enclosing each (innermost first) reads from that item, any other from the run's data.</summary>
        private bool TryResolve(string path, List<Scope> scopes, out JsonElement value)
        {
            var segments = path.Split('.');
            value = data;
            var start = 0;
            for (var i = scopes.Count - 1; i >= 0; i--)
            {
                if (scopes[i].Name == segments[0])
                {
                    value = scopes[i].Item;
                    start = 1;
                    break;
                }
            }

            for (var s = start; s < segments.Length; s++)
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segments[s], out value))
                {
                    value = default;
                    return false;
                }
            }

            return value.ValueKind != JsonValueKind.Undefined;
        }

        private void Report(string code, string message, string field, int line, List<Scope> scopes)
        {
            Add(Issue(code, message, field, line, scopes));
        }

        private void Add(object issue)
        {
            if (Issues.Count >= MaxIssues)
            {
                Issues.Add(new { code = "text.more_issues", message = $"More than {MaxIssues} values can't be written; only the first {MaxIssues} are listed.", field = "text" });
                throw new Stop();
            }

            Issues.Add(issue);
        }
    }

    private static string Where(List<Scope> scopes) =>
        scopes.Count == 0 ? "" : " (" + string.Join(", ", scopes.Select(s => $"item {s.Position} of {Short(s.List)}")) + ")";

    private static object Issue(string code, string message, string field, int line, List<Scope> scopes) =>
        new { code, message, field, line, items = scopes.Select(s => s.Position).ToArray() };

    private static string? ScalarText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            try
            {
                return value.GetString();
            }
            catch (InvalidOperationException)
            {
                return "\uD800"; // an unpaired surrogate escaped in the data: refused as a character below
            }
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    /// <summary>A decimal as plain digits (no exponent), as the data has it.</summary>
    private static string NumberText(decimal n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>The number of decimals a number really has (trailing zeros don't count).</summary>
    private static int Scale(decimal n)
    {
        var text = n.ToString(CultureInfo.InvariantCulture);
        var point = text.IndexOf('.', StringComparison.Ordinal);
        return point < 0 ? 0 : text[(point + 1)..].TrimEnd('0').Length;
    }

    private static decimal Pow10(int n)
    {
        var result = 1m;
        for (var i = 0; i < n; i++)
        {
            result *= 10;
        }

        return result;
    }

    /// <summary>CR, LF and every other control character except tab, and unpaired surrogates: a value can't add a line.</summary>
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

            if (char.IsSurrogate(c) || (char.IsControl(c) && c != '\t'))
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
            return true;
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

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"^\{\{#each\s+(?<path>[^\s{}]+)(\s+as\s+(?<as>[A-Za-z][A-Za-z0-9]{0,29}))?\s*\}\}$", RegexOptions.CultureInvariant)]
    private static partial Regex EachLine();

    [GeneratedRegex(@"^\{\{#if\s+(?<path>[^\s{}]+)\s*\}\}$", RegexOptions.CultureInvariant)]
    private static partial Regex IfLine();

    /// <summary>Anything that looks like a block marker: on a line that isn't exactly one, it is a mistake, never text.</summary>
    [GeneratedRegex(@"\{\{\s*(#|/|else\s*\}\})", RegexOptions.CultureInvariant)]
    private static partial Regex BlockLike();

    [GeneratedRegex(@"^-?\d+(\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex InvariantNumber();
}
