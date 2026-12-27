using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>A reason an XML template or schema can't be used. <see cref="Code"/> is stable (<c>xml.*</c>); the message never contains a data value.</summary>
public sealed record XmlTemplateProblem(string Code, string Message);

/// <summary>
/// Settings and rules of the Generate XML step (ADR 0073): an XML document of the author's design, filled from the run's data, with elements repeated for
/// the items of a list (<c>v:each</c>) or left out when a value is empty (<c>v:if</c>), optionally checked against an XSD, stored as the run's document.
/// </summary>
public static class GenerateXmlStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const int MaxTemplateLength = 64 * 1024;

    /// <summary>A workflow definition is at most 500,000 characters (<c>WorkflowDefinition.MaxDefinitionChars</c>), so the pasted schema stays well below it.</summary>
    public const int MaxSchemaLength = 200_000;

    public const string DefaultFileName = "document";

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string Template(JsonElement config) => Text(config, "xml");

    public static string Schema(JsonElement config) => Text(config, "schema");

    /// <summary>Indented unless the step says <c>indent: false</c>.</summary>
    public static bool Indent(JsonElement config) =>
        !(config.ValueKind == JsonValueKind.Object && config.TryGetProperty("indent", out var v) && v.ValueKind == JsonValueKind.False);

    /// <summary>The problems that can be found without data: field, code and message. The shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Code, string Message)> Check(JsonElement config)
    {
        var (template, problem) = XmlDocumentTemplate.Parse(Template(config));
        if (problem is not null)
        {
            yield return ("xml", problem.Code, problem.Message);
        }

        var schemaText = Schema(config);
        if (schemaText.Trim().Length == 0)
        {
            yield break;
        }

        var (schema, schemaProblem) = XmlSchemaCheck.Compile(schemaText);
        if (schemaProblem is not null)
        {
            yield return ("schema", schemaProblem.Code, schemaProblem.Message);
        }
        else if (template is not null && XmlSchemaCheck.CheckRoot(schema!, template.RootName) is { } root)
        {
            yield return ("schema", root.Code, root.Message);
        }
    }
}

/// <summary>
/// The XML template of a Generate XML step (ADR 0073), parsed once and filled per run. <c>{{path}}</c> pieces are allowed in text and attribute values only
/// and are written through <see cref="XmlWriter"/>, so a value can never add or close an element. Attributes in the namespace
/// <see cref="VersoNamespace"/> repeat an element (<c>each</c>, <c>as</c>) or leave it out (<c>if</c>) and are removed from the output, with the
/// namespace's declaration. No message here contains a data value.
/// </summary>
public sealed partial class XmlDocumentTemplate
{
    public const string VersoNamespace = "urn:verso:xml-template";
    public const int MaxNesting = 3;
    public const int MaxDirectives = 20;
    public const int MaxItems = 100_000;
    public const long MaxFileBytes = 25L * 1024 * 1024;
    public const int MaxIssues = 20;
    public const string DefaultItemName = "item";
    public const string Position = "verso.position";

    /// <summary>The values Verso fills in under <c>verso.</c>; <see cref="Position"/> only inside a repeated element.</summary>
    public static readonly IReadOnlyList<string> ReservedNames = ["verso.executionId", "verso.workflow", "verso.workflowVersion", "verso.startedAt", Position];

    private static readonly XNamespace Verso = VersoNamespace;
    private static readonly XName EachName = Verso + "each";
    private static readonly XName AsName = Verso + "as";
    private static readonly XName IfName = Verso + "if";

    private readonly XDocument _document;

    private XmlDocumentTemplate(XDocument document) => _document = document;

    /// <summary>The root element's name, for the schema check.</summary>
    public XName RootName => _document.Root!.Name;

    /// <summary>The namespaces of every element and attribute, for the checks of a Call SOAP service step (ADR 0082).</summary>
    public IEnumerable<string> Namespaces =>
        _document.Descendants().SelectMany(e => e.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Name.NamespaceName).Prepend(e.Name.NamespaceName)).Distinct();

    /// <summary>
    /// The template checked without data: well-formed, no DTD, UTF-8, pieces only in text and attribute values, valid directives.
    /// <paramref name="moreReserved"/>: further <c>verso.</c> values the caller fills in (a SOAP request may hold the run's document, ADR 0082).
    /// </summary>
    public static (XmlDocumentTemplate? Template, XmlTemplateProblem? Problem) Parse(string? text, IReadOnlyCollection<string>? moreReserved = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, new("xml.template_invalid", "Type the XML of the document."));
        }

        if (text.Length > GenerateXmlStep.MaxTemplateLength)
        {
            return (null, new("xml.template_invalid", $"The XML is at most {GenerateXmlStep.MaxTemplateLength / 1024} KB."));
        }

        if (text.Contains("<!DOCTYPE", StringComparison.Ordinal) || text.Contains("<!ENTITY", StringComparison.Ordinal))
        {
            return (null, new("xml.dtd_not_allowed", "The XML can't have a DOCTYPE or entity declarations."));
        }

        XDocument document;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(text.Trim()), settings);
            document = XDocument.Load(reader, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            return (null, new(
                "xml.template_invalid",
                $"The XML isn't well-formed (line {ex.LineNumber}, position {ex.LinePosition}). A {{{{ }}}} piece can only be used in text or in an attribute value, never in a name."));
        }

        if (document.Declaration?.Encoding is { Length: > 0 } encoding && !encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return (null, new("xml.encoding_not_supported", "Only UTF-8 is supported: leave the encoding out of the XML declaration or write encoding=\"UTF-8\"."));
        }

        if (document.Root is null)
        {
            return (null, new("xml.template_invalid", "The XML has no element."));
        }

        var directives = 0;
        var problem = CheckElement(document.Root, [], isRoot: true, [.. ReservedNames, .. moreReserved ?? []], ref directives);
        return problem is null ? (new XmlDocumentTemplate(document), null) : (null, problem);
    }

    private static XmlTemplateProblem? CheckElement(XElement element, List<string> scopes, bool isRoot, IReadOnlyCollection<string> reserved, ref int directives)
    {
        var line = LineOf(element);
        if (element.Name.Namespace == Verso)
        {
            return new("xml.directive_unknown", $"Line {line}: an element can't be in the Verso namespace ({VersoNamespace}); only the attributes each, as and if can.");
        }

        string? each = null;
        string? asName = null;
        var valued = new List<string>(); // the other attributes' values, filled per item when the element repeats
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                if (attribute.Value.Contains("{{", StringComparison.Ordinal))
                {
                    return new("xml.token_not_allowed", $"Line {line}: a namespace can't be made from a {{{{ }}}} piece.");
                }

                continue;
            }

            if (attribute.Name.Namespace == Verso)
            {
                if (attribute.Name != EachName && attribute.Name != AsName && attribute.Name != IfName)
                {
                    return new("xml.directive_unknown", $"Line {line}: '{Short(attribute.Name.LocalName)}' isn't a Verso attribute. Use each, as or if.");
                }

                if (isRoot)
                {
                    return new("xml.directive_on_root", $"Line {line}: the root element can't be repeated or left out: put each or if on an element inside it.");
                }

                if (++directives > MaxDirectives)
                {
                    return new("xml.each_invalid", $"A template has at most {MaxDirectives} each and if attributes.");
                }

                var value = attribute.Value.Trim();
                if (attribute.Name == AsName)
                {
                    asName = value;
                    directives--; // 'as' belongs to its 'each'
                    continue;
                }

                if (!DataPath.IsValid(value))
                {
                    return new("xml.each_invalid", $"Line {line}: {attribute.Name.LocalName} needs a data path, such as payments or invoice.lines.");
                }

                if (attribute.Name == EachName)
                {
                    each = value;
                }

                continue;
            }

            valued.Add(attribute.Value);
        }

        if (asName is not null && each is null)
        {
            return new("xml.each_invalid", $"Line {line}: 'as' names the item of an 'each' on the same element.");
        }

        var inner = scopes;
        if (each is not null)
        {
            var name = asName ?? DefaultItemName;
            if (!ItemNameRegex().IsMatch(name) || name == "verso")
            {
                return new("xml.each_invalid", $"Line {line}: 'as' is a name of letters and digits starting with a letter, such as line (not verso).");
            }

            if (scopes.Contains(name, StringComparer.Ordinal))
            {
                return new("xml.each_invalid", $"Line {line}: '{name}' already names the item of an outer 'each'. Choose another name with 'as'.");
            }

            if (scopes.Count >= MaxNesting)
            {
                return new("xml.each_invalid", $"Line {line}: repeated elements can be nested at most {MaxNesting} deep.");
            }

            inner = [.. scopes, name];
        }

        foreach (var value in valued)
        {
            if (CheckPieces(value, inner, reserved, line) is { } inValue)
            {
                return inValue;
            }
        }

        foreach (var node in element.Nodes())
        {
            var problem = node switch
            {
                XElement child => CheckElement(child, inner, isRoot: false, reserved, ref directives),
                XCData cdata when cdata.Value.Contains("{{", StringComparison.Ordinal) => TokenNotAllowed(line),
                XCData => null,
                XText text => CheckPieces(text.Value, inner, reserved, LineOf(text, line)),
                XComment comment when comment.Value.Contains("{{", StringComparison.Ordinal) => TokenNotAllowed(line),
                XProcessingInstruction pi when pi.Data.Contains("{{", StringComparison.Ordinal) => TokenNotAllowed(line),
                _ => null,
            };
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private static XmlTemplateProblem TokenNotAllowed(int line) =>
        new("xml.token_not_allowed", $"Line {line}: a {{{{ }}}} piece can't be inside a comment, a CDATA section or a processing instruction: use it in text or in an attribute value.");

    private static XmlTemplateProblem? CheckPieces(string text, List<string> scopes, IReadOnlyCollection<string> reserved, int line)
    {
        var segments = Segments(text, out var broken);
        if (broken is not null)
        {
            return new("xml.template_invalid", $"Line {line}: {broken}");
        }

        foreach (var segment in segments)
        {
            if (segment.Path is not { } path)
            {
                continue;
            }

            if (!DataPath.IsValid(path))
            {
                return new("xml.template_invalid", $"Line {line}: a piece inside {{{{ }}}} isn't a valid data path (such as invoice.number).");
            }

            if (path.StartsWith("verso.", StringComparison.Ordinal))
            {
                if (!reserved.Contains(path))
                {
                    return new("xml.reserved_unknown", $"Line {line}: '{Short(path)}' isn't a value Verso fills in. Choose one from the list.");
                }

                if (path == Position && scopes.Count == 0)
                {
                    return new("xml.reserved_unknown", $"Line {line}: {Position} can only be used inside a repeated element (each).");
                }
            }
        }

        return null;
    }

    private readonly record struct Segment(string? Literal, string? Path);

    /// <summary>The text cut into literal text and <c>{{path}}</c> pieces; <paramref name="problem"/> is set for a lone <c>{{</c> or <c>}}</c>.</summary>
    private static List<Segment> Segments(string text, out string? problem)
    {
        problem = null;
        var segments = new List<Segment>();
        var literal = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    problem = "a {{ has no closing }}.";
                    return segments;
                }

                if (literal.Length > 0)
                {
                    segments.Add(new(literal.ToString(), null));
                    literal.Clear();
                }

                segments.Add(new(null, text[(i + 2)..close].Trim()));
                i = close + 2;
                continue;
            }

            if (text.AsSpan(i).StartsWith("}}", StringComparison.Ordinal))
            {
                problem = "a }} has no opening {{.";
                return segments;
            }

            literal.Append(text[i++]);
        }

        if (literal.Length > 0)
        {
            segments.Add(new(literal.ToString(), null));
        }

        return segments;
    }

    /// <summary>The result of filling the template: the file, or the issues (code, message, field, element, line), never a value.</summary>
    public sealed record Rendered(byte[]? Bytes, IReadOnlyList<object> Issues, int Repeated);

    public Rendered Render(JsonElement data, IReadOnlyDictionary<string, string> reserved, bool indent, CancellationToken ct = default) =>
        Render(data, reserved, indent, fragment: false, ct);

    /// <summary>
    /// The finished file for this run, UTF-8 without a byte-order mark, with an XML declaration (none for a <paramref name="fragment"/>, which goes into other XML). <paramref name="reserved"/> holds the <c>verso.</c> values of
    /// the run (<see cref="MetadataFileStep.ReservedValues"/>). Issues: <c>xml.value_missing</c>, <c>xml.value_not_scalar</c>, <c>xml.list_invalid</c>,
    /// <c>xml.character_invalid</c>, <c>xml.too_many_items</c>, <c>xml.too_large</c>, then <c>xml.more_issues</c> after <see cref="MaxIssues"/>.
    /// </summary>
    public Rendered Render(JsonElement data, IReadOnlyDictionary<string, string> reserved, bool indent, bool fragment, CancellationToken ct)
    {
        var writer = new Writer(data, reserved, ct);
        var output = new CappedStream(MaxFileBytes);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = fragment,
            Indent = indent,
            IndentChars = "  ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Entitize,
            CheckCharacters = true,
            NamespaceHandling = NamespaceHandling.OmitDuplicates,
        };
        try
        {
            using (var xml = XmlWriter.Create(output, settings))
            {
                xml.WriteStartDocument();
                writer.Element(xml, _document.Root!, [], "");
                xml.WriteEndDocument();
            }
        }
        catch (StopRendering)
        {
            // An issue limit was reached; the issues say which.
        }
        catch (CappedStream.TooLarge)
        {
            writer.Issues.Add(Issue("xml.too_large", $"The finished file is larger than {MaxFileBytes / (1024 * 1024)} MB.", "xml", "", 0));
        }

        return writer.Issues.Count > 0 ? new(null, writer.Issues, writer.Repeated) : new(output.ToArray(), [], writer.Repeated);
    }

    private sealed class StopRendering : Exception;

    private sealed record Scope(string Name, JsonElement Item, int Position);

    private sealed class Writer(JsonElement data, IReadOnlyDictionary<string, string> reserved, CancellationToken ct)
    {
        public List<object> Issues { get; } = [];

        public int Repeated { get; private set; }

        private bool Failing => Issues.Count > 0;

        public void Element(XmlWriter xml, XElement element, List<Scope> scopes, string parentPath)
        {
            ct.ThrowIfCancellationRequested();
            var line = LineOf(element);
            var name = element.Name.LocalName;
            if (element.Attribute(IfName) is { } condition && !IsFilled(condition.Value.Trim(), scopes))
            {
                return;
            }

            if (element.Attribute(EachName) is not { } each)
            {
                One(xml, element, scopes, parentPath + "/" + name);
                return;
            }

            var listPath = each.Value.Trim();
            if (!TryResolve(listPath, scopes, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                Add(Issue(
                    "xml.list_invalid",
                    list.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? $"Line {line}: the element repeats for each item of '{Short(listPath)}', but it is missing or null in the data."
                        : $"Line {line}: the element repeats for each item of '{Short(listPath)}', but it isn't a list.",
                    listPath, parentPath + "/" + name, line));
                return;
            }

            var itemName = element.Attribute(AsName)?.Value.Trim() ?? DefaultItemName;
            var position = 0;
            foreach (var item in list.EnumerateArray())
            {
                position++;
                if (++Repeated > MaxItems)
                {
                    Issues.Add(Issue("xml.too_many_items", $"The file would have more than {MaxItems:N0} repeated elements.", listPath, parentPath + "/" + name, line));
                    throw new StopRendering();
                }

                One(xml, element, [.. scopes, new Scope(itemName, item, position)], $"{parentPath}/{name}[{position}]");
            }
        }

        private void One(XmlWriter xml, XElement element, List<Scope> scopes, string path)
        {
            var line = LineOf(element);
            xml.WriteStartElement(PrefixOf(element, element.Name.Namespace), element.Name.LocalName, element.Name.NamespaceName);
            foreach (var attribute in element.Attributes())
            {
                if (attribute.IsNamespaceDeclaration)
                {
                    if (attribute.Value == VersoNamespace)
                    {
                        continue;
                    }

                    if (attribute.Name.Namespace == XNamespace.None)
                    {
                        xml.WriteAttributeString("xmlns", attribute.Value);
                    }
                    else
                    {
                        xml.WriteAttributeString("xmlns", attribute.Name.LocalName, XNamespace.Xmlns.NamespaceName, attribute.Value);
                    }

                    continue;
                }

                if (attribute.Name.Namespace == Verso)
                {
                    continue;
                }

                var value = Fill(attribute.Value, scopes, path + "/@" + attribute.Name.LocalName, line);
                var ns = attribute.Name.Namespace;
                xml.WriteAttributeString(ns == XNamespace.None ? null : PrefixOf(element, ns), attribute.Name.LocalName, ns == XNamespace.None ? null : ns.NamespaceName, value);
            }

            var hasElements = element.Elements().Any();
            foreach (var node in element.Nodes())
            {
                switch (node)
                {
                    case XElement child:
                        Element(xml, child, scopes, path);
                        break;
                    case XCData cdata:
                        xml.WriteCData(cdata.Value);
                        break;
                    case XText text when hasElements && string.IsNullOrWhiteSpace(text.Value):
                        break; // the template's own layout between elements
                    case XText text:
                        xml.WriteString(Fill(text.Value, scopes, path, LineOf(text, line)));
                        break;
                    case XComment comment:
                        xml.WriteComment(comment.Value);
                        break;
                    case XProcessingInstruction pi:
                        xml.WriteProcessingInstruction(pi.Target, pi.Data);
                        break;
                }
            }

            xml.WriteEndElement();
        }

        private static string? PrefixOf(XElement element, XNamespace ns) => ns == XNamespace.None ? "" : element.GetPrefixOfNamespace(ns) ?? "";

        private string Fill(string text, List<Scope> scopes, string elementPath, int line)
        {
            if (!text.Contains("{{", StringComparison.Ordinal))
            {
                return text;
            }

            var result = new StringBuilder();
            foreach (var segment in Segments(text, out _))
            {
                if (segment.Path is not { } path)
                {
                    result.Append(segment.Literal);
                    continue;
                }

                string? value;
                if (path.StartsWith("verso.", StringComparison.Ordinal))
                {
                    value = path == Position ? scopes[^1].Position.ToString(System.Globalization.CultureInfo.InvariantCulture) : reserved.GetValueOrDefault(path);
                    if (value is null)
                    {
                        Add(Issue("xml.value_missing", $"Line {line}: '{Short(path)}' has no value.", path, elementPath, line));
                        continue;
                    }
                }
                else
                {
                    if (!TryResolve(path, scopes, out var element))
                    {
                        Add(Issue("xml.value_missing", $"Line {line}: the file needs a value, but '{Short(path)}' is missing or null in the data.", path, elementPath, line));
                        continue;
                    }

                    value = ApiFetchStep.ScalarText(element);
                    if (value is null)
                    {
                        Add(Issue("xml.value_not_scalar", $"Line {line}: '{Short(path)}' holds {(element.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be written. Repeat an element for a list with each.", path, elementPath, line));
                        continue;
                    }
                }

                if (MetadataFileStep.HasInvalidXmlCharacter(value))
                {
                    Add(Issue("xml.character_invalid", $"Line {line}: '{Short(path)}' has a character that XML can't hold (a control character).", path, elementPath, line));
                    continue;
                }

                result.Append(value);
            }

            return Failing ? "" : result.ToString();
        }

        private bool IsFilled(string path, List<Scope> scopes) =>
            TryResolve(path, scopes, out var value) && value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!.Length > 0,
                JsonValueKind.Array => value.GetArrayLength() > 0,
                _ => true,
            };

        /// <summary>A path whose first name is an item of an enclosing <c>each</c> (innermost first) reads from that item, any other from the run's data.</summary>
        private bool TryResolve(string path, List<Scope> scopes, out JsonElement value)
        {
            var dot = path.IndexOf('.', StringComparison.Ordinal);
            var first = dot < 0 ? path : path[..dot];
            for (var i = scopes.Count - 1; i >= 0; i--)
            {
                if (scopes[i].Name != first)
                {
                    continue;
                }

                if (dot < 0)
                {
                    value = scopes[i].Item;
                    return value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                }

                return DataPath.TryResolve(scopes[i].Item, path[(dot + 1)..], out value);
            }

            return DataPath.TryResolve(data, path, out value);
        }

        private void Add(object issue)
        {
            if (Issues.Count >= MaxIssues)
            {
                Issues.Add(new { code = "xml.more_issues", message = $"More than {MaxIssues} values can't be written; only the first {MaxIssues} are listed.", field = "xml" });
                throw new StopRendering();
            }

            Issues.Add(issue);
        }
    }

    private static object Issue(string code, string message, string field, string element, int line) => new { code, message, field, element, line };

    private static int LineOf(XObject node, int fallback = 0) => node is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : fallback;

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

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
/// The optional XSD check of a Generate XML step (ADR 0073): one self-contained XSD 1.0 file, read with no resolver (nothing is fetched from the network or
/// the disk) and no DTD. Validation issues name the element path, the line and the position in the finished file, never a value (.NET's own messages can
/// repeat the value, so they are not passed on).
/// </summary>
public static class XmlSchemaCheck
{
    private const string XsdNamespace = "http://www.w3.org/2001/XMLSchema";
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(60);

    public static (XmlSchemaSet? Schema, XmlTemplateProblem? Problem) Compile(string text)
    {
        if (text.Length > GenerateXmlStep.MaxSchemaLength)
        {
            return (null, new("xml.schema_unreadable", $"The schema is at most {GenerateXmlStep.MaxSchemaLength:N0} characters."));
        }

        if (text.Contains("<!DOCTYPE", StringComparison.Ordinal) || text.Contains("<!ENTITY", StringComparison.Ordinal))
        {
            return (null, new("xml.schema_unreadable", "The schema can't have a DOCTYPE or entity declarations."));
        }

        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using (var scan = XmlReader.Create(new StringReader(text.Trim()), settings))
            {
                while (scan.Read())
                {
                    if (scan.NodeType == XmlNodeType.Element && scan.NamespaceURI == XsdNamespace
                        && (scan.LocalName is "include" or "redefine" or "override" || (scan.LocalName == "import" && scan.GetAttribute("schemaLocation") is not null)))
                    {
                        return (null, new(
                            "xml.schema_reference_not_allowed",
                            $"Line {((IXmlLineInfo)scan).LineNumber}: the schema refers to another file (xs:{scan.LocalName}). Paste one schema that holds everything it needs."));
                    }
                }
            }

            var errors = new List<XmlSchemaException>();
            using var reader = XmlReader.Create(new StringReader(text.Trim()), settings);
            var schema = XmlSchema.Read(reader, (_, e) => { if (e.Severity == XmlSeverityType.Error) { errors.Add(e.Exception); } });
            var set = new XmlSchemaSet { XmlResolver = null };
            set.ValidationEventHandler += (_, e) => { if (e.Severity == XmlSeverityType.Error) { errors.Add(e.Exception); } };
            if (schema is not null && errors.Count == 0)
            {
                set.Add(schema);
                set.Compile();
            }

            if (errors.Count > 0 || schema is null)
            {
                var first = errors.FirstOrDefault();
                return (null, new("xml.schema_unreadable", first is null ? "The schema can't be read." : $"The schema can't be used (line {first.LineNumber}, position {first.LinePosition}): {first.Message}"));
            }

            return (set, null);
        }
        catch (Exception ex) when (ex is XmlException or XmlSchemaException)
        {
            var (line, position) = ex is XmlException x ? (x.LineNumber, x.LinePosition) : (((XmlSchemaException)ex).LineNumber, ((XmlSchemaException)ex).LinePosition);
            return (null, new("xml.schema_unreadable", $"The schema isn't a readable XSD (line {line}, position {position})."));
        }
    }

    /// <summary>The template's root element must be declared at the top of the schema.</summary>
    public static XmlTemplateProblem? CheckRoot(XmlSchemaSet schema, XName root) =>
        schema.GlobalElements.Contains(new XmlQualifiedName(root.LocalName, root.NamespaceName))
            ? null
            : new("xml.schema_unreadable", $"The schema doesn't declare the template's root element '{root.LocalName}'{(root.NamespaceName.Length > 0 ? $" in namespace {root.NamespaceName}" : "")}.");

    /// <summary>The finished file checked against the schema: issues <c>xml.schema_invalid</c> (at most 20, then <c>xml.more_issues</c>), never a value.</summary>
    public static IReadOnlyList<object> Validate(XmlSchemaSet schema, byte[] xml, CancellationToken ct = default)
    {
        var issues = new List<object>();
        var path = new List<(string Name, Dictionary<string, int> Children)> { ("", new Dictionary<string, int>(StringComparer.Ordinal)) };
        XmlReader? reader = null;
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            ValidationType = ValidationType.Schema,
            Schemas = schema,
            ValidationFlags = XmlSchemaValidationFlags.None,
        };
        settings.ValidationEventHandler += (_, e) =>
        {
            if (e.Severity != XmlSeverityType.Error)
            {
                return;
            }

            if (issues.Count >= XmlDocumentTemplate.MaxIssues)
            {
                if (issues.Count == XmlDocumentTemplate.MaxIssues)
                {
                    issues.Add(new { code = "xml.more_issues", message = $"More than {XmlDocumentTemplate.MaxIssues} places don't match the schema; only the first {XmlDocumentTemplate.MaxIssues} are listed.", field = "schema" });
                }

                return;
            }

            // An element's own problems (an unexpected element, a bad attribute) are reported while the reader stands on it, before it is put on the path;
            // problems found at its end (a missing child, a bad value) while the reader stands on its end, when it is still on the path.
            var current = "";
            if (reader is { NodeType: XmlNodeType.Element } r)
            {
                var n = path[^1].Children.GetValueOrDefault(r.LocalName) + 1;
                current = "/" + (n > 1 ? $"{r.LocalName}[{n}]" : r.LocalName);
            }

            var where = string.Concat(path.Skip(1).Select(p => "/" + p.Name)) + current;
            issues.Add(new
            {
                code = "xml.schema_invalid",
                message = $"The file doesn't match the schema at {(where.Length > 0 ? where : "the root")} (line {e.Exception.LineNumber}, position {e.Exception.LinePosition}).",
                field = "schema",
                element = where,
                line = e.Exception.LineNumber,
            });
        };

        var clock = Stopwatch.StartNew();
        using (reader = XmlReader.Create(new MemoryStream(xml), settings))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > TimeLimit)
                {
                    throw new StepException("xml.schema_timeout", "Checking the file against the schema took too long.", retryable: false);
                }

                if (!reader.Read())
                {
                    break;
                }

                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        var siblings = path[^1].Children;
                        var n = siblings[reader.LocalName] = siblings.GetValueOrDefault(reader.LocalName) + 1;
                        var name = n > 1 ? $"{reader.LocalName}[{n}]" : reader.LocalName;
                        if (!reader.IsEmptyElement)
                        {
                            path.Add((name, new Dictionary<string, int>(StringComparer.Ordinal)));
                        }

                        break;
                    case XmlNodeType.EndElement:
                        path.RemoveAt(path.Count - 1);
                        break;
                }
            }
        }

        return issues;
    }
}
