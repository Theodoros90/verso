using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>A reason a JSON template or schema can't be used. <see cref="Code"/> is stable (<c>json.*</c>); the message never contains a data value.</summary>
public sealed record JsonTemplateProblem(string Code, string Message);

/// <summary>
/// Settings and rules of the Generate JSON step (ADR 0074): a JSON document of the author's design filled from the run's data (<c>template</c>), or the data at
/// a path written as it is (<c>data</c>), optionally checked against a JSON Schema (a fixed subset of 2020-12), stored as the run's document.
/// </summary>
public static class GenerateJsonStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const string ModeTemplate = "template";
    public const string ModeData = "data";
    public const int MaxTemplateLength = 64 * 1024;

    /// <summary>As for Generate XML's XSD: a workflow definition is at most 500,000 characters.</summary>
    public const int MaxSchemaLength = 200_000;

    public const string DefaultFileName = "document";

    public static readonly IReadOnlyDictionary<string, string> Modes = new Dictionary<string, string>
    {
        [ModeTemplate] = "A template of my own",
        [ModeData] = "The data as it is",
    };

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    /// <summary>The step's mode; anything but <c>data</c> is a template.</summary>
    public static string Mode(JsonElement config) => Text(config, "mode") == ModeData ? ModeData : ModeTemplate;

    public static string Template(JsonElement config) => Text(config, "json");

    public static string DataPathOf(JsonElement config) => Text(config, "dataPath").Trim();

    public static string Schema(JsonElement config) => Text(config, "schema");

    /// <summary>Indented unless the step says <c>indent: false</c>.</summary>
    public static bool Indent(JsonElement config) =>
        !(config.ValueKind == JsonValueKind.Object && config.TryGetProperty("indent", out var v) && v.ValueKind == JsonValueKind.False);

    /// <summary>The problems that can be found without data: field, code and message. The shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Code, string Message)> Check(JsonElement config)
    {
        if (Mode(config) == ModeData)
        {
            var path = DataPathOf(config);
            if (path.Length > 0 && !DataPath.IsValid(path))
            {
                yield return ("dataPath", "json.data_path_invalid", "The data path is a field such as invoice or batch.payments; leave it empty for all the run's data.");
            }
        }
        else if (JsonDocumentTemplate.Parse(Template(config)).Problem is { } problem)
        {
            yield return ("json", problem.Code, problem.Message);
        }

        var schemaText = Schema(config);
        if (schemaText.Trim().Length > 0 && JsonSchemaCheck.Compile(schemaText).Problem is { } schemaProblem)
        {
            yield return ("schema", schemaProblem.Code, schemaProblem.Message);
        }
    }
}

/// <summary>
/// The JSON template of a Generate JSON step (ADR 0074), parsed once and filled per run. Pieces follow the JSON rules of Write metadata file (ADR 0046
/// addendum 1): a piece standing as a value is written as JSON, a piece inside a string as escaped text, never a property name. Objects with <c>v:</c> keys
/// repeat an array element per item of a list (<c>v:each</c>, <c>v:as</c>, <c>v:item</c>) or leave a value out (<c>v:if</c>, <c>v:value</c>). Everything is
/// written through <see cref="Utf8JsonWriter"/>, so a value can never change the file's structure. No message here contains a data value.
/// </summary>
public sealed partial class JsonDocumentTemplate
{
    public const int MaxNesting = 3;
    public const int MaxDirectives = 20;
    public const int MaxItems = 100_000;
    public const long MaxFileBytes = 25L * 1024 * 1024;
    public const int MaxDepth = 64;
    public const int MaxIssues = 20;
    public const string DefaultItemName = "item";
    public const string Position = XmlDocumentTemplate.Position;

    private const char Open = '\uE000';
    private const char Close = '\uE001';

    /// <summary>The values Verso fills in under <c>verso.</c>, the same as Generate XML's; <see cref="Position"/> only inside a <c>v:each</c>.</summary>
    public static IReadOnlyList<string> ReservedNames => XmlDocumentTemplate.ReservedNames;

    /// <summary>The run's document, only in the JSON body of a Deliver via API step (ADR 0081): a file can't hold itself.</summary>
    public static readonly IReadOnlyList<string> DocumentNames =
        ["verso.document.fileName", "verso.document.contentType", "verso.document.sizeBytes", "verso.document.sha256", DocumentContent];

    /// <summary>The document's bytes in base64.</summary>
    public const string DocumentContent = "verso.document.content";

    private static readonly HashSet<string> NumericReserved = new(StringComparer.Ordinal) { "verso.workflowVersion", "verso.document.sizeBytes" };

    private abstract record Node;

    /// <summary>A value of the template without pieces, written as typed.</summary>
    private sealed record Raw(JsonElement Value) : Node;

    /// <summary>A string of the template without pieces.</summary>
    private sealed record Literal(string Value) : Node;

    /// <summary>A piece standing as a whole value.</summary>
    private sealed record Piece(string Path) : Node;

    /// <summary>A string with one or more pieces inside it: text parts and paths.</summary>
    private sealed record Text(IReadOnlyList<(string? Literal, string? Path)> Parts) : Node;

    private sealed record ObjectNode(IReadOnlyList<(string Name, Node Value)> Properties) : Node;

    private sealed record ArrayNode(IReadOnlyList<Node> Items) : Node;

    private sealed record Each(string List, string As, Node Item) : Node;

    private sealed record If(string Path, Node Value) : Node;

    private enum Place
    {
        Root,
        Value,
        ArrayElement,
    }

    private readonly Node _root;

    private JsonDocumentTemplate(Node root) => _root = root;

    /// <summary>The template checked without data: valid JSON once its pieces are filled, pieces only as values or inside strings, valid directives.</summary>
    public static (JsonDocumentTemplate? Template, JsonTemplateProblem? Problem) Parse(string? text, bool allowDocument = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, new("json.template_invalid", allowDocument ? "Type the JSON to send." : "Type the JSON of the document."));
        }

        if (text.Length > GenerateJsonStep.MaxTemplateLength)
        {
            return (null, new("json.template_invalid", $"The JSON is at most {GenerateJsonStep.MaxTemplateLength / 1024} KB."));
        }

        if (text.Contains(Open) || text.Contains(Close))
        {
            return (null, new("json.template_invalid", "The JSON has a character Verso keeps for its own use (U+E000 or U+E001)."));
        }

        var (marked, pieces, problem) = Mark(text.Trim());
        if (problem is not null)
        {
            return (null, problem);
        }

        if (!allowDocument && pieces.FirstOrDefault(p => DocumentNames.Contains(p.Path)).Path is { } documentPath)
        {
            return (null, new("json.reserved_unknown", $"'{documentPath}' can't be used here: this step makes the document."));
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(marked!, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = MaxDepth });
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return (null, new(
                "json.template_invalid",
                $"The JSON isn't valid (line {(ex.LineNumber ?? 0) + 1}). A {{{{ }}}} piece stands as a whole value, such as \"amount\": {{{{p.amount}}}}, or sits inside a text value in quotes."));
        }

        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            return (null, new("json.template_invalid", "The JSON must be an object { } or a list [ ]."));
        }

        var directives = 0;
        try
        {
            var node = Convert(root, Place.Root, [], "$", pieces, ref directives);
            return (new JsonDocumentTemplate(node), null);
        }
        catch (TemplateError error)
        {
            return (null, error.Problem);
        }
    }

    private sealed class TemplateError(JsonTemplateProblem problem) : Exception(problem.Message)
    {
        public JsonTemplateProblem Problem { get; } = problem;
    }

    private static TemplateError Error(string code, string message) => new(new JsonTemplateProblem(code, message));

    /// <summary>
    /// The template with each piece replaced by a marker <c>U+E000 n U+E001</c>: inside quotes for a piece standing as a value, as it is for a piece inside a
    /// string. <paramref name="pieces"/> lists each piece's path and whether it stood as a value.
    /// </summary>
    private static (string? Text, List<(string Path, bool AsValue)> Pieces, JsonTemplateProblem? Problem) Mark(string text)
    {
        var pieces = new List<(string Path, bool AsValue)>();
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
                var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    return (null, pieces, new("json.template_invalid", "A {{ has no closing }}."));
                }

                var path = text[(i + 2)..close].Trim();
                var marker = $"{Open}{pieces.Count.ToString(CultureInfo.InvariantCulture)}{Close}";
                pieces.Add((path, !inString));
                sb.Append(inString ? marker : "\"" + marker + "\"");
                i = close + 2;
                continue;
            }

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

        return (sb.ToString(), pieces, null);
    }

    private static Node Convert(JsonElement element, Place place, List<string> scopes, string at, List<(string Path, bool AsValue)> pieces, ref int directives)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return ConvertString(element.GetString()!, scopes, at, pieces);
            case JsonValueKind.Array:
            {
                var items = new List<Node>();
                var n = 0;
                foreach (var item in element.EnumerateArray())
                {
                    items.Add(Convert(item, Place.ArrayElement, scopes, $"{at}[{n++}]", pieces, ref directives));
                }

                return new ArrayNode(items);
            }

            case JsonValueKind.Object:
                break;
            default:
                return new Raw(element);
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var isDirective = false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Contains(Open))
            {
                throw Error("json.token_not_allowed", $"At {at}: a {{{{ }}}} piece can't be a property name. Use it as a value, or inside a text value.");
            }

            if (!names.Add(property.Name))
            {
                throw Error("json.template_invalid", $"At {at}: the property '{Short(property.Name)}' is there twice.");
            }

            isDirective |= property.Name.StartsWith("v:", StringComparison.Ordinal);
        }

        if (!isDirective)
        {
            var properties = new List<(string, Node)>();
            foreach (var property in element.EnumerateObject())
            {
                properties.Add((property.Name, Convert(property.Value, Place.Value, scopes, $"{at}.{property.Name}", pieces, ref directives)));
            }

            return new ObjectNode(properties);
        }

        if (place == Place.Root)
        {
            throw Error("json.directive_invalid", "The whole file can't be repeated or left out: put v:each or v:if inside it.");
        }

        if (++directives > MaxDirectives)
        {
            throw Error("json.each_invalid", $"A template has at most {MaxDirectives} v:each and v:if.");
        }

        if (names.Contains("v:each"))
        {
            if (place != Place.ArrayElement)
            {
                throw Error("json.directive_invalid", $"At {at}: v:each repeats items of a list, so it stands inside [ ], such as \"payments\": [ {{ \"v:each\": \"payments\", \"v:item\": {{ … }} }} ].");
            }

            Only(element, at, "v:each", "v:as", "v:item");
            var list = DirectivePath(element, "v:each", at);
            var name = "item";
            if (element.TryGetProperty("v:as", out var asValue))
            {
                name = asValue.ValueKind == JsonValueKind.String ? asValue.GetString()!.Trim() : "";
            }

            if (!ItemNameRegex().IsMatch(name) || name == "verso" || name.Contains(Open))
            {
                throw Error("json.each_invalid", $"At {at}: v:as is a name of letters and digits starting with a letter, such as line (not verso).");
            }

            if (scopes.Contains(name, StringComparer.Ordinal))
            {
                throw Error("json.each_invalid", $"At {at}: '{name}' already names the item of an outer v:each. Choose another name with v:as.");
            }

            if (scopes.Count >= MaxNesting)
            {
                throw Error("json.each_invalid", $"At {at}: v:each can be nested at most {MaxNesting} deep.");
            }

            if (!element.TryGetProperty("v:item", out var item))
            {
                throw Error("json.directive_invalid", $"At {at}: v:each needs v:item, the value written for each item.");
            }

            return new Each(list, name, Convert(item, Place.Value, [.. scopes, name], at + ".v:item", pieces, ref directives));
        }

        if (names.Contains("v:if"))
        {
            Only(element, at, "v:if", "v:value");
            var path = DirectivePath(element, "v:if", at);
            if (!element.TryGetProperty("v:value", out var value))
            {
                throw Error("json.directive_invalid", $"At {at}: v:if needs v:value, the value written when the field has one.");
            }

            return new If(path, Convert(value, Place.Value, scopes, at + ".v:value", pieces, ref directives));
        }

        var unknown = element.EnumerateObject().First(p => p.Name.StartsWith("v:", StringComparison.Ordinal)).Name;
        throw Error("json.directive_invalid", $"At {at}: '{Short(unknown)}' isn't a Verso directive. Use v:each (with v:as and v:item) or v:if (with v:value).");
    }

    private static void Only(JsonElement element, string at, params string[] allowed)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                throw Error("json.directive_invalid", $"At {at}: an object with {allowed[0]} holds only {string.Join(", ", allowed)}; '{Short(property.Name)}' can't be in it.");
            }
        }
    }

    private static string DirectivePath(JsonElement element, string name, string at)
    {
        var value = element.GetProperty(name);
        var path = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
        return DataPath.IsValid(path) && !path.Contains(Open) && !path.StartsWith("verso.", StringComparison.Ordinal)
            ? path
            : throw Error("json.each_invalid", $"At {at}: {name} needs a data path in quotes, such as \"payments\" or \"invoice.lines\" (not a {{{{ }}}} piece).");
    }

    private static Node ConvertString(string value, List<string> scopes, string at, List<(string Path, bool AsValue)> pieces)
    {
        if (!value.Contains(Open))
        {
            return new Literal(value);
        }

        var parts = new List<(string?, string?)>();
        var i = 0;
        while (i < value.Length)
        {
            var open = value.IndexOf(Open, i);
            if (open < 0)
            {
                parts.Add((value[i..], null));
                break;
            }

            if (open > i)
            {
                parts.Add((value[i..open], null));
            }

            var close = value.IndexOf(Close, open);
            var (path, asValue) = pieces[int.Parse(value.AsSpan(open + 1, close - open - 1), CultureInfo.InvariantCulture)];
            CheckPath(path, scopes, at);
            if (asValue)
            {
                return new Piece(path); // the marker stood alone in the quotes Verso added
            }

            parts.Add((null, path));
            i = close + 1;
        }

        return new Text(parts);
    }

    private static void CheckPath(string path, List<string> scopes, string at)
    {
        if (!DataPath.IsValid(path))
        {
            throw Error("json.template_invalid", $"At {at}: a piece inside {{{{ }}}} isn't a valid data path (such as invoice.number).");
        }

        if (!path.StartsWith("verso.", StringComparison.Ordinal))
        {
            return;
        }

        if (!ReservedNames.Contains(path) && !DocumentNames.Contains(path))
        {
            throw Error("json.reserved_unknown", $"At {at}: '{Short(path)}' isn't a value Verso fills in. Choose one from the list.");
        }

        if (path == Position && scopes.Count == 0)
        {
            throw Error("json.reserved_unknown", $"At {at}: {Position} can only be used inside v:each.");
        }
    }

    // ----- Writing -----

    /// <summary>
    /// Text is written as it is: the file isn't HTML, so &lt;, &gt;, &amp; and letters outside ASCII aren't turned into \u escapes. Quotes, backslashes and
    /// control characters are still escaped, so a value can't leave its string.
    /// </summary>
    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    /// <summary>The result of filling the template: the file, or the issues (code, message, field, path), never a value.</summary>
    public sealed record Rendered(byte[]? Bytes, IReadOnlyList<object> Issues, int Repeated);

    /// <summary>
    /// The finished file for this run, UTF-8 without a byte-order mark. <paramref name="reserved"/> holds the <c>verso.</c> values of the run. Issues:
    /// <c>json.value_missing</c>, <c>json.value_not_scalar</c>, <c>json.list_invalid</c>, <c>json.character_invalid</c>, <c>json.too_many_items</c>,
    /// <c>json.too_large</c>, <c>json.too_deep</c>, then <c>json.more_issues</c> after <see cref="MaxIssues"/>.
    /// </summary>
    public Rendered Render(JsonElement data, IReadOnlyDictionary<string, string> reserved, bool indent, CancellationToken ct = default) =>
        Write(indent, w => w.Value(_root, [], "$"), data, reserved, ct);

    /// <summary>The data at <paramref name="path"/> (all the run's data when empty) written as it is (<c>mode: data</c>).</summary>
    public static Rendered RenderData(JsonElement data, string path, bool indent, CancellationToken ct = default) =>
        Write(indent, w => w.DataAt(path), data, new Dictionary<string, string>(), ct);

    private static Rendered Write(bool indent, Action<Writer> body, JsonElement data, IReadOnlyDictionary<string, string> reserved, CancellationToken ct)
    {
        var output = new CappedStream(MaxFileBytes);
        var options = new JsonWriterOptions { Indented = indent, IndentSize = 2, NewLine = "\n", Encoder = Encoder, MaxDepth = MaxDepth + 1 };
        // Not disposed on the way out of a failure: Dispose would flush a half-written file into the capped stream.
        var json = new Utf8JsonWriter(output, options);
        var writer = new Writer(json, data, reserved, ct);
        try
        {
            body(writer);
            json.Flush();
            json.Dispose();
        }
        catch (StopRendering)
        {
            // An issue limit was reached; the issues say which.
        }
        catch (CappedStream.TooLarge)
        {
            writer.Issues.Add(Issue("json.too_large", $"The finished file is larger than {MaxFileBytes / (1024 * 1024)} MB.", "$"));
        }

        if (writer.Issues.Count > 0)
        {
            return new(null, writer.Issues, writer.Repeated);
        }

        var bytes = output.ToArray();
        try
        {
            using var check = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = MaxDepth + 1 });
        }
        catch (JsonException)
        {
            // Every value goes through the writer, so this can't happen; a broken file is never stored.
            throw new StepException("json.write_failed", "The finished file isn't valid JSON.", retryable: false);
        }

        return new(bytes, [], writer.Repeated);
    }

    private sealed class StopRendering : Exception;

    private sealed record Scope(string Name, JsonElement Item, int Position);

    private sealed class Writer(Utf8JsonWriter json, JsonElement data, IReadOnlyDictionary<string, string> reserved, CancellationToken ct)
    {
        private const int FlushAt = 64 * 1024;

        public List<object> Issues { get; } = [];

        public int Repeated { get; private set; }

        public void DataAt(string path)
        {
            JsonElement value = data;
            if (path.Length > 0 && !TryResolve(path, [], out value))
            {
                Add(Issue("json.value_missing", $"The file is the data at '{Short(path)}', but it is missing in the data.", path));
                return;
            }

            Element(value, path.Length > 0 ? path : "$", "$");
        }

        public void Value(Node node, List<Scope> scopes, string at)
        {
            ct.ThrowIfCancellationRequested();
            switch (node)
            {
                case Raw raw:
                    raw.Value.WriteTo(json); // through the writer, so indentation applies; numbers keep their digits
                    break;
                case Literal literal:
                    json.WriteStringValue(literal.Value);
                    break;
                case Piece piece:
                    WritePiece(piece.Path, scopes, at);
                    break;
                case Text text:
                    json.WriteStringValue(Fill(text, scopes, at));
                    break;
                case ObjectNode obj:
                    Start(at);
                    json.WriteStartObject();
                    foreach (var (name, value) in obj.Properties)
                    {
                        if (Present(value, scopes) is not { } shown)
                        {
                            continue;
                        }

                        json.WritePropertyName(name);
                        Value(shown, scopes, $"{at}.{name}");
                    }

                    json.WriteEndObject();
                    break;
                case ArrayNode array:
                    Start(at);
                    json.WriteStartArray();
                    var index = 0;
                    foreach (var item in array.Items)
                    {
                        if (item is Each each)
                        {
                            Repeat(each, scopes, at, ref index);
                        }
                        else if (Present(item, scopes) is { } shown)
                        {
                            Value(shown, scopes, $"{at}[{index++}]");
                        }
                    }

                    json.WriteEndArray();
                    break;
                case If or Each:
                    // Present() unwraps v:if and arrays expand v:each before a value is written; the parser allows them nowhere else.
                    throw new InvalidOperationException("A directive was reached outside its place.");
            }

            if (json.BytesPending > FlushAt)
            {
                json.Flush();
            }
        }

        private void Repeat(Each each, List<Scope> scopes, string at, ref int index)
        {
            if (!TryResolve(each.List, scopes, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                Add(Issue(
                    "json.list_invalid",
                    list.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? $"At {at}: items are repeated for each item of '{Short(each.List)}', but it is missing or null in the data."
                        : $"At {at}: items are repeated for each item of '{Short(each.List)}', but it isn't a list.",
                    each.List,
                    at));
                return;
            }

            var position = 0;
            foreach (var item in list.EnumerateArray())
            {
                position++;
                if (++Repeated > MaxItems)
                {
                    Issues.Add(Issue("json.too_many_items", $"The file would have more than {MaxItems:N0} repeated items.", each.List, at));
                    throw new StopRendering();
                }

                List<Scope> inner = [.. scopes, new Scope(each.As, item, position)];
                if (Present(each.Item, inner) is { } shown)
                {
                    Value(shown, inner, $"{at}[{index++}]");
                }
            }
        }

        /// <summary>The value to write, with any <c>v:if</c> around it unwrapped; null when a <c>v:if</c> leaves it out.</summary>
        private Node? Present(Node node, List<Scope> scopes)
        {
            while (node is If condition)
            {
                if (!IsFilled(condition.Path, scopes))
                {
                    return null;
                }

                node = condition.Value;
            }

            return node;
        }

        private void Start(string at)
        {
            if (json.CurrentDepth >= MaxDepth)
            {
                Issues.Add(Issue("json.too_deep", $"At {at}: the file would be nested more than {MaxDepth} levels deep.", at));
                throw new StopRendering();
            }
        }

        private void WritePiece(string path, List<Scope> scopes, string at)
        {
            if (path.StartsWith("verso.", StringComparison.Ordinal))
            {
                if (path == Position)
                {
                    json.WriteNumberValue(scopes[^1].Position);
                }
                else if (reserved.GetValueOrDefault(path) is not { } text)
                {
                    Add(Issue("json.value_missing", $"At {at}: '{Short(path)}' has no value.", path, at));
                    json.WriteNullValue();
                }
                else if (NumericReserved.Contains(path))
                {
                    json.WriteNumberValue(long.Parse(text, CultureInfo.InvariantCulture));
                }
                else
                {
                    json.WriteStringValue(text);
                }

                return;
            }

            if (!TryResolve(path, scopes, out var value))
            {
                Add(Issue("json.value_missing", $"At {at}: the file needs a value, but '{Short(path)}' is missing in the data.", path, at));
                json.WriteNullValue();
                return;
            }

            Element(value, path, at);
        }

        /// <summary>A value of the data as JSON: text, numbers exactly as in the data (their own digits), true / false / null, groups and lists.</summary>
        private void Element(JsonElement value, string path, string at)
        {
            if (json.CurrentDepth + DepthOf(value) > MaxDepth)
            {
                Issues.Add(Issue("json.too_deep", $"At {at}: the file would be nested more than {MaxDepth} levels deep.", path, at));
                throw new StopRendering();
            }

            try
            {
                value.WriteTo(json);
            }
            catch (ArgumentException)
            {
                // A lone surrogate in a text value: JSON written as UTF-8 can't hold it.
                Add(Issue("json.character_invalid", $"At {at}: '{Short(path)}' has a character that can't be written (an unpaired surrogate).", path, at));
                json.WriteNullValue();
            }

            if (json.BytesPending > FlushAt)
            {
                json.Flush();
            }
        }

        private static int DepthOf(JsonElement value)
        {
            var deepest = 0;
            var stack = new Stack<(JsonElement Value, int Depth)>();
            stack.Push((value, 0));
            while (stack.Count > 0)
            {
                var (current, depth) = stack.Pop();
                if (current.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                {
                    continue;
                }

                deepest = Math.Max(deepest, depth + 1);
                if (deepest > MaxDepth)
                {
                    return deepest;
                }

                if (current.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in current.EnumerateObject())
                    {
                        stack.Push((property.Value, depth + 1));
                    }
                }
                else
                {
                    foreach (var item in current.EnumerateArray())
                    {
                        stack.Push((item, depth + 1));
                    }
                }
            }

            return deepest;
        }

        private string Fill(Text text, List<Scope> scopes, string at)
        {
            var result = new StringBuilder();
            foreach (var (literal, path) in text.Parts)
            {
                if (path is null)
                {
                    result.Append(literal);
                    continue;
                }

                string? value;
                if (path.StartsWith("verso.", StringComparison.Ordinal))
                {
                    value = path == Position ? scopes[^1].Position.ToString(CultureInfo.InvariantCulture) : reserved.GetValueOrDefault(path);
                    if (value is null)
                    {
                        Add(Issue("json.value_missing", $"At {at}: '{Short(path)}' has no value.", path, at));
                        continue;
                    }
                }
                else
                {
                    if (!TryResolve(path, scopes, out var element) || element.ValueKind == JsonValueKind.Null)
                    {
                        Add(Issue("json.value_missing", $"At {at}: the text needs a value, but '{Short(path)}' is missing or null in the data.", path, at));
                        continue;
                    }

                    value = ApiFetchStep.ScalarText(element);
                    if (value is null && element.ValueKind == JsonValueKind.String)
                    {
                        // Text .NET can't read as a string: an unpaired surrogate escaped in the data.
                        Add(Issue("json.character_invalid", $"At {at}: '{Short(path)}' has a character that can't be written (an unpaired surrogate).", path, at));
                        continue;
                    }

                    if (value is null)
                    {
                        Add(Issue("json.value_not_scalar", $"At {at}: '{Short(path)}' holds {(element.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}, which can't be written inside text. Write it as a whole value, without quotes.", path, at));
                        continue;
                    }
                }

                if (HasLoneSurrogate(value))
                {
                    Add(Issue("json.character_invalid", $"At {at}: '{Short(path)}' has a character that can't be written (an unpaired surrogate).", path, at));
                    continue;
                }

                result.Append(value);
            }

            return Issues.Count > 0 ? "" : result.ToString();
        }

        private bool IsFilled(string path, List<Scope> scopes) =>
            TryResolve(path, scopes, out var value) && value.ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.String => value.GetString()!.Length > 0,
                JsonValueKind.Array => value.GetArrayLength() > 0,
                _ => true,
            };

        /// <summary>
        /// The value at a path, JSON null included (written as null); false only when it is missing. A path whose first name is an item of an enclosing
        /// <c>v:each</c> (innermost first) reads from that item, any other from the run's data.
        /// </summary>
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

        private void Add(object issue)
        {
            if (Issues.Count >= MaxIssues)
            {
                Issues.Add(new { code = "json.more_issues", message = $"More than {MaxIssues} values can't be written; only the first {MaxIssues} are listed.", field = "json" });
                throw new StopRendering();
            }

            Issues.Add(issue);
        }
    }

    private static bool HasLoneSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static object Issue(string code, string message, string field, string? at = null) => new { code, message, field, path = at ?? field };

    internal static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]{0,29}$", RegexOptions.CultureInvariant)]
    private static partial Regex ItemNameRegex();

    /// <summary>A memory stream that refuses to grow past its limit, so an over-large file stops while it is being written.</summary>
    private sealed class CappedStream(long limit) : MemoryStream
    {
        public sealed class TooLarge : Exception;

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }

        private void Check(int count)
        {
            if (Length + count > limit)
            {
                throw new TooLarge();
            }
        }
    }
}

/// <summary>
/// The optional JSON Schema check of a Generate JSON step (ADR 0074): a fixed subset of JSON Schema 2020-12, written for Verso (no package). Any keyword
/// outside the subset is refused when the step is checked, so no rule is believed checked that isn't. <c>$ref</c> reaches only <c>#/$defs/…</c> of the same
/// schema: nothing is ever fetched. Issues name the output's JSON path, the keyword and the schema path, never a value.
/// </summary>
public static partial class JsonSchemaCheck
{
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The keywords that are checked.</summary>
    public static readonly IReadOnlyList<string> Keywords =
    [
        "type", "enum", "const", "properties", "required", "additionalProperties", "items", "minItems", "maxItems", "uniqueItems", "minLength", "maxLength",
        "pattern", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "format", "allOf", "anyOf", "oneOf", "not", "$ref", "$defs",
    ];

    /// <summary>The keywords that only describe and are ignored.</summary>
    public static readonly IReadOnlyList<string> Annotations =
        ["$schema", "$id", "$comment", "title", "description", "default", "examples", "deprecated", "readOnly", "writeOnly"];

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "null", "boolean", "object", "array", "number", "integer", "string" };

    /// <summary>A schema ready to check files with: its root, its definitions and its patterns compiled once.</summary>
    public sealed class Compiled
    {
        internal Compiled(JsonElement root, IReadOnlyDictionary<string, JsonElement> defs, IReadOnlyDictionary<string, Regex> patterns)
        {
            Root = root;
            Defs = defs;
            Patterns = patterns;
        }

        internal JsonElement Root { get; }

        internal IReadOnlyDictionary<string, JsonElement> Defs { get; }

        /// <summary>By schema path.</summary>
        internal IReadOnlyDictionary<string, Regex> Patterns { get; }
    }

    private sealed class SchemaError(string code, string message) : Exception(message)
    {
        public JsonTemplateProblem Problem { get; } = new(code, message);
    }

    public static (Compiled? Schema, JsonTemplateProblem? Problem) Compile(string text)
    {
        if (text.Length > GenerateJsonStep.MaxSchemaLength)
        {
            return (null, new("json.schema_unreadable", $"The schema is at most {GenerateJsonStep.MaxSchemaLength:N0} characters."));
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(text.Trim(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, MaxDepth = JsonDocumentTemplate.MaxDepth });
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return (null, new("json.schema_unreadable", $"The schema isn't valid JSON (line {(ex.LineNumber ?? 0) + 1})."));
        }

        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
        {
            return (null, new("json.schema_unreadable", "A schema is a JSON object { } (or true / false)."));
        }

        var defs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("$defs", out var defsElement))
        {
            if (defsElement.ValueKind != JsonValueKind.Object)
            {
                return (null, new("json.schema_unreadable", "$defs is an object of named schemas (at #/$defs)."));
            }

            foreach (var def in defsElement.EnumerateObject())
            {
                defs[def.Name] = def.Value;
            }
        }

        var patterns = new Dictionary<string, Regex>(StringComparer.Ordinal);
        try
        {
            Walk(root, "#", isRoot: true, defs, patterns);
            foreach (var name in defs.Keys)
            {
                CheckCycle(name, defs, []);
            }
        }
        catch (SchemaError error)
        {
            return (null, error.Problem);
        }

        return (new Compiled(root, defs, patterns), null);
    }

    private static void Walk(JsonElement schema, string at, bool isRoot, Dictionary<string, JsonElement> defs, Dictionary<string, Regex> patterns)
    {
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return;
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw Unreadable($"{at} must be a schema: an object {{ }} or true / false.");
        }

        foreach (var property in schema.EnumerateObject())
        {
            var value = property.Value;
            var here = $"{at}/{property.Name}";
            switch (property.Name)
            {
                case var annotation when Annotations.Contains(annotation):
                    break;
                case "$defs":
                    if (!isRoot)
                    {
                        throw new SchemaError("json.schema_keyword_unsupported", $"{here}: Verso reads $defs only at the top of the schema. Move the definition there.");
                    }

                    foreach (var def in value.EnumerateObject())
                    {
                        Walk(def.Value, $"{here}/{def.Name}", isRoot: false, defs, patterns);
                    }

                    break;
                case "$ref":
                    var name = value.ValueKind == JsonValueKind.String ? RefName(value.GetString()!) : null;
                    if (name is null)
                    {
                        throw new SchemaError("json.schema_reference_not_allowed", $"{here}: $ref can only point at a definition of this schema, such as #/$defs/payment. Nothing is fetched from another file or address.");
                    }

                    if (!defs.ContainsKey(name))
                    {
                        throw Unreadable($"{here}: the schema has no definition '{JsonDocumentTemplate.Short(name)}' under $defs.");
                    }

                    break;
                case "type":
                    var ok = value.ValueKind switch
                    {
                        JsonValueKind.String => Types.Contains(value.GetString()!),
                        JsonValueKind.Array => value.GetArrayLength() > 0 && value.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String && Types.Contains(t.GetString()!)),
                        _ => false,
                    };
                    if (!ok)
                    {
                        throw Unreadable($"{here}: type is one of {string.Join(", ", Types)}, or a list of them.");
                    }

                    break;
                case "enum":
                    if (value.ValueKind != JsonValueKind.Array)
                    {
                        throw Unreadable($"{here}: enum is a list of the allowed values.");
                    }

                    break;
                case "const":
                    break;
                case "properties":
                    if (value.ValueKind != JsonValueKind.Object)
                    {
                        throw Unreadable($"{here}: properties is an object of schemas.");
                    }

                    foreach (var p in value.EnumerateObject())
                    {
                        Walk(p.Value, $"{here}/{p.Name}", isRoot: false, defs, patterns);
                    }

                    break;
                case "required":
                    if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String))
                    {
                        throw Unreadable($"{here}: required is a list of property names.");
                    }

                    break;
                case "additionalProperties" or "items" or "not":
                    if (property.Name == "items" && value.ValueKind == JsonValueKind.Array)
                    {
                        throw new SchemaError("json.schema_keyword_unsupported", $"{here}: items as a list (an older draft) isn't checked by Verso; use one schema for every item.");
                    }

                    Walk(value, here, isRoot: false, defs, patterns);
                    break;
                case "minItems" or "maxItems" or "minLength" or "maxLength":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var count) || count < 0)
                    {
                        throw Unreadable($"{here}: {property.Name} is a whole number, 0 or more.");
                    }

                    break;
                case "uniqueItems":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw Unreadable($"{here}: uniqueItems is true or false.");
                    }

                    break;
                case "pattern":
                    if (value.ValueKind != JsonValueKind.String)
                    {
                        throw Unreadable($"{here}: pattern is a regular expression in quotes.");
                    }

                    try
                    {
                        patterns[here] = new Regex(value.GetString()!, RegexOptions.CultureInvariant, PatternTimeout);
                    }
                    catch (ArgumentException)
                    {
                        throw Unreadable($"{here}: the pattern isn't a regular expression Verso can read.");
                    }

                    break;
                case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum":
                    if (value.ValueKind != JsonValueKind.Number)
                    {
                        throw Unreadable($"{here}: {property.Name} is a number.");
                    }

                    break;
                case "multipleOf":
                    if (value.ValueKind != JsonValueKind.Number || value.GetDouble() <= 0)
                    {
                        throw Unreadable($"{here}: multipleOf is a number above 0.");
                    }

                    break;
                case "format":
                    if (value.ValueKind != JsonValueKind.String)
                    {
                        throw Unreadable($"{here}: format is a name in quotes, such as date.");
                    }

                    break;
                case "allOf" or "anyOf" or "oneOf":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
                    {
                        throw Unreadable($"{here}: {property.Name} is a list of one or more schemas.");
                    }

                    var n = 0;
                    foreach (var sub in value.EnumerateArray())
                    {
                        Walk(sub, $"{here}/{n++}", isRoot: false, defs, patterns);
                    }

                    break;
                default:
                    throw new SchemaError(
                        "json.schema_keyword_unsupported",
                        $"{here}: Verso doesn't check '{JsonDocumentTemplate.Short(property.Name)}'. It checks {string.Join(", ", Keywords)}; remove the keyword or check it another way.");
            }
        }
    }

    private static SchemaError Unreadable(string message) => new("json.schema_unreadable", message);

    private static string? RefName(string reference)
    {
        const string prefix = "#/$defs/";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var name = reference[prefix.Length..];
        return name.Length > 0 && !name.Contains('/') && !name.Contains('~') && !name.Contains('%') ? name : null;
    }

    /// <summary>A definition that reaches itself through <c>$ref</c>, <c>allOf</c>, <c>anyOf</c>, <c>oneOf</c> or <c>not</c> without going into a value would loop for ever.</summary>
    private static void CheckCycle(string name, Dictionary<string, JsonElement> defs, List<string> path)
    {
        if (path.Contains(name, StringComparer.Ordinal))
        {
            throw Unreadable($"#/$defs/{JsonDocumentTemplate.Short(name)} refers to itself without going into a property or an item.");
        }

        List<string> next = [.. path, name];
        foreach (var target in DirectRefs(defs[name]))
        {
            CheckCycle(target, defs, next);
        }
    }

    private static IEnumerable<string> DirectRefs(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String && RefName(reference.GetString()!) is { } name)
        {
            yield return name;
        }

        foreach (var keyword in (string[])["allOf", "anyOf", "oneOf"])
        {
            if (schema.TryGetProperty(keyword, out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var sub in list.EnumerateArray())
                {
                    foreach (var inner in DirectRefs(sub))
                    {
                        yield return inner;
                    }
                }
            }
        }

        if (schema.TryGetProperty("not", out var not))
        {
            foreach (var inner in DirectRefs(not))
            {
                yield return inner;
            }
        }
    }

    // ----- Checking a file -----

    private sealed class Stop : Exception;

    /// <summary>The finished file checked against the schema: issues <c>json.schema_invalid</c> (at most 20, then <c>json.more_issues</c>), never a value.</summary>
    public static IReadOnlyList<object> Validate(Compiled schema, byte[] json, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonDocumentTemplate.MaxDepth + 1 });
        var checker = new Checker(schema, ct);
        try
        {
            checker.Check(schema.Root, doc.RootElement, "$", "#", record: true);
        }
        catch (Stop)
        {
            // The issue limit was reached.
        }

        return checker.Issues;
    }

    private sealed class Checker(Compiled schema, CancellationToken ct)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public List<object> Issues { get; } = [];

        /// <summary>Whether the value passes. With <paramref name="record"/> every failure is listed; without, the first ends the check (anyOf, oneOf, not).</summary>
        public bool Check(JsonElement s, JsonElement value, string path, string at, bool record)
        {
            ct.ThrowIfCancellationRequested();
            if (_clock.Elapsed > TimeLimit)
            {
                throw new StepException("json.schema_timeout", "Checking the file against the schema took too long.", retryable: false);
            }

            if (s.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (s.ValueKind == JsonValueKind.False)
            {
                return Fail(record, path, at, "false", $"{Where(path)} isn't allowed by the schema ({at}).");
            }

            var ok = true;
            foreach (var property in s.EnumerateObject())
            {
                var keyword = property.Name;
                var rule = property.Value;
                var here = $"{at}/{keyword}";
                var passed = keyword switch
                {
                    "$ref" => Check(schema.Defs[RefName(rule.GetString()!)!], value, path, "#/$defs/" + RefName(rule.GetString()!), record),
                    "type" => TypeMatches(rule, value) || Fail(record, path, here),
                    "enum" => rule.EnumerateArray().Any(e => JsonElement.DeepEquals(e, value)) || Fail(record, path, here),
                    "const" => JsonElement.DeepEquals(rule, value) || Fail(record, path, here),
                    "properties" => Properties(rule, value, path, here, record),
                    "required" => Required(rule, value, path, here, record),
                    "additionalProperties" => Additional(s, rule, value, path, here, record),
                    "items" => Items(rule, value, path, here, record),
                    "minItems" => value.ValueKind != JsonValueKind.Array || value.GetArrayLength() >= rule.GetInt64() || Fail(record, path, here),
                    "maxItems" => value.ValueKind != JsonValueKind.Array || value.GetArrayLength() <= rule.GetInt64() || Fail(record, path, here),
                    "uniqueItems" => rule.ValueKind != JsonValueKind.True || value.ValueKind != JsonValueKind.Array || Unique(value) || Fail(record, path, here),
                    "minLength" => value.ValueKind != JsonValueKind.String || Length(value) >= rule.GetInt64() || Fail(record, path, here),
                    "maxLength" => value.ValueKind != JsonValueKind.String || Length(value) <= rule.GetInt64() || Fail(record, path, here),
                    "pattern" => value.ValueKind != JsonValueKind.String || Matches(schema.Patterns[here], value.GetString()!) || Fail(record, path, here),
                    "format" => value.ValueKind != JsonValueKind.String || FormatMatches(rule.GetString()!, value.GetString()!) || Fail(record, path, here),
                    "minimum" => value.ValueKind != JsonValueKind.Number || Compare(value, rule) >= 0 || Fail(record, path, here),
                    "maximum" => value.ValueKind != JsonValueKind.Number || Compare(value, rule) <= 0 || Fail(record, path, here),
                    "exclusiveMinimum" => value.ValueKind != JsonValueKind.Number || Compare(value, rule) > 0 || Fail(record, path, here),
                    "exclusiveMaximum" => value.ValueKind != JsonValueKind.Number || Compare(value, rule) < 0 || Fail(record, path, here),
                    "multipleOf" => value.ValueKind != JsonValueKind.Number || MultipleOf(value, rule) || Fail(record, path, here),
                    "allOf" => AllOf(rule, value, path, here, record),
                    "anyOf" => rule.EnumerateArray().Select((sub, i) => (sub, i)).Any(x => Check(x.sub, value, path, $"{here}/{x.i}", record: false)) || Fail(record, path, here),
                    "oneOf" => rule.EnumerateArray().Select((sub, i) => (sub, i)).Count(x => Check(x.sub, value, path, $"{here}/{x.i}", record: false)) == 1 || Fail(record, path, here),
                    "not" => !Check(rule, value, path, here, record: false) || Fail(record, path, here),
                    _ => true, // annotations and $defs
                };
                if (!passed)
                {
                    ok = false;
                    if (!record)
                    {
                        return false;
                    }
                }
            }

            return ok;
        }

        private bool Properties(JsonElement rule, JsonElement value, string path, string at, bool record)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            var ok = true;
            foreach (var p in rule.EnumerateObject())
            {
                if (value.TryGetProperty(p.Name, out var child) && !Check(p.Value, child, Child(path, p.Name), $"{at}/{p.Name}", record))
                {
                    ok = false;
                    if (!record)
                    {
                        return false;
                    }
                }
            }

            return ok;
        }

        private bool Required(JsonElement rule, JsonElement value, string path, string at, bool record)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            var ok = true;
            foreach (var name in rule.EnumerateArray().Select(r => r.GetString()!))
            {
                if (!value.TryGetProperty(name, out _))
                {
                    ok = Fail(record, path, at, "required", $"{Where(path)} has no property '{JsonDocumentTemplate.Short(name)}', which the schema requires ({at}).");
                    if (!record)
                    {
                        return false;
                    }
                }
            }

            return ok;
        }

        private bool Additional(JsonElement s, JsonElement rule, JsonElement value, string path, string at, bool record)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            var known = s.TryGetProperty("properties", out var properties) ? properties : default;
            var ok = true;
            foreach (var p in value.EnumerateObject())
            {
                if (known.ValueKind == JsonValueKind.Object && known.TryGetProperty(p.Name, out _))
                {
                    continue;
                }

                var passed = rule.ValueKind == JsonValueKind.False
                    ? Fail(record, Child(path, p.Name), at, "additionalProperties", $"{Where(Child(path, p.Name))} is a property the schema doesn't allow ({at}).")
                    : Check(rule, p.Value, Child(path, p.Name), at, record);
                if (!passed)
                {
                    ok = false;
                    if (!record)
                    {
                        return false;
                    }
                }
            }

            return ok;
        }

        private bool Items(JsonElement rule, JsonElement value, string path, string at, bool record)
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                return true;
            }

            var ok = true;
            var i = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (!Check(rule, item, $"{path}[{i++}]", at, record))
                {
                    ok = false;
                    if (!record)
                    {
                        return false;
                    }
                }
            }

            return ok;
        }

        private bool AllOf(JsonElement rule, JsonElement value, string path, string at, bool record)
        {
            var ok = true;
            var i = 0;
            foreach (var sub in rule.EnumerateArray())
            {
                if (!Check(sub, value, path, $"{at}/{i++}", record))
                {
                    ok = false;
                    if (!record)
                    {
                        return false;
                    }
                }
            }

            return ok;
        }

        private bool Fail(bool record, string path, string at) =>
            Fail(record, path, at, at[(at.LastIndexOf('/') + 1)..], $"{Where(path)} doesn't match the schema's {at[(at.LastIndexOf('/') + 1)..]} ({at}).");

        private bool Fail(bool record, string path, string at, string keyword, string message)
        {
            if (!record)
            {
                return false;
            }

            if (Issues.Count >= JsonDocumentTemplate.MaxIssues)
            {
                Issues.Add(new { code = "json.more_issues", message = $"More than {JsonDocumentTemplate.MaxIssues} places don't match the schema; only the first {JsonDocumentTemplate.MaxIssues} are listed.", field = "schema" });
                throw new Stop();
            }

            Issues.Add(new { code = "json.schema_invalid", message, field = "schema", path, keyword, schemaPath = at });
            return false;
        }

        private static bool Matches(Regex pattern, string value)
        {
            try
            {
                return pattern.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                throw new StepException("json.schema_timeout", "A pattern of the schema took too long to check a value.", retryable: false);
            }
        }
    }

    private static string Where(string path) => path == "$" ? "The file" : path;

    private static string Child(string path, string name) => SimpleName().IsMatch(name) ? $"{path}.{name}" : $"{path}['{name.Replace("'", "\\'", StringComparison.Ordinal)}']";

    private static bool TypeMatches(JsonElement rule, JsonElement value) => rule.ValueKind == JsonValueKind.Array
        ? rule.EnumerateArray().Any(t => IsType(t.GetString()!, value))
        : IsType(rule.GetString()!, value);

    private static bool IsType(string type, JsonElement value) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && IsWhole(value),
        _ => false,
    };

    /// <summary>A number with no fraction, 1.0 included (as JSON Schema says).</summary>
    private static bool IsWhole(JsonElement value) => value.TryGetDecimal(out var d)
        ? decimal.Truncate(d) == d
        : double.IsFinite(value.GetDouble()) && Math.Floor(value.GetDouble()) == value.GetDouble();

    private static int Compare(JsonElement a, JsonElement b) => a.TryGetDecimal(out var x) && b.TryGetDecimal(out var y)
        ? x.CompareTo(y)
        : a.GetDouble().CompareTo(b.GetDouble());

    private static bool MultipleOf(JsonElement value, JsonElement divisor)
    {
        if (value.TryGetDecimal(out var v) && divisor.TryGetDecimal(out var m) && m != 0)
        {
            return v % m == 0;
        }

        var q = value.GetDouble() / divisor.GetDouble();
        return double.IsFinite(q) && Math.Abs(q - Math.Round(q)) < 1e-9;
    }

    /// <summary>Characters as JSON Schema counts them: Unicode code points.</summary>
    private static long Length(JsonElement value) => value.GetString()!.EnumerateRunes().LongCount();

    private static bool Unique(JsonElement array)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return array.EnumerateArray().All(item => seen.Add(Canonical(item)));
    }

    /// <summary>A text equal for equal JSON values: properties sorted, numbers by value.</summary>
    private static string Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", value.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.Number => value.TryGetDecimal(out var d) ? NumberText(d) : value.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        JsonValueKind.String => JsonSerializer.Serialize(value.GetString()),
        _ => value.GetRawText(),
    };

    /// <summary>A decimal without trailing zeros, so 1, 1.0 and 1.00 give the same text.</summary>
    private static string NumberText(decimal d)
    {
        var text = d.ToString(CultureInfo.InvariantCulture);
        if (text.Contains('.', StringComparison.Ordinal))
        {
            text = text.TrimEnd('0').TrimEnd('.');
        }

        return text == "-0" ? "0" : text;
    }

    /// <summary>The formats Verso checks; any other is ignored, as JSON Schema allows.</summary>
    public static readonly IReadOnlyList<string> CheckedFormats = ["date", "date-time", "uuid"];

    private static bool FormatMatches(string format, string value) => format switch
    {
        "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "date-time" => DateTimeRegex().IsMatch(value) && DateTimeOffset.TryParse(value.ToUpperInvariant(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "uuid" => Guid.TryParseExact(value, "D", out _),
        _ => true,
    };

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2}(\.\d+)?([Zz]|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex DateTimeRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleName();
}
