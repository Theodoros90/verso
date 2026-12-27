using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Verso.Application.Connections;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Call SOAP service step (ADR 0082): the author types what goes inside the envelope's Body (and Header) as Generate XML templates,
/// and chooses which parts of the answer to keep. No message here contains a data value.
/// </summary>
public static partial class CallSoapStep
{
    public const string Reads = "reads";
    public const string Changes = "changes";
    public const string Done = "done";
    public const string Fault = "fault";
    public const string Failed = "failed";
    public const string RequestId = "verso.requestId";
    public const int MaxHeaderLength = 16 * 1024;
    public const int MaxActionLength = 500;
    public const int MaxValuesLength = 8000;
    public const int MaxValues = 30;
    public const int MaxKeptBytes = 256 * 1024;
    public const int DefaultMaxResponseKB = 256;
    public const int DefaultTimeoutSeconds = 30;

    public static readonly IReadOnlyDictionary<string, string> Versions = new Dictionary<string, string>
    {
        [SoapEnvelope.Version11] = "SOAP 1.1",
        [SoapEnvelope.Version12] = "SOAP 1.2",
    };

    /// <summary>The <c>verso.</c> values a request may use besides those of Generate XML: the run's document and the request id.</summary>
    public static readonly IReadOnlyList<string> MoreReserved = [.. JsonDocumentTemplate.DocumentNames, RequestId];

    public static string Text(JsonElement config, string name) => DeliverApiStep.Text(config, name);

    public static string Version(JsonElement config) => Text(config, "version") == SoapEnvelope.Version12 ? SoapEnvelope.Version12 : SoapEnvelope.Version11;

    /// <summary>Whether the call changes data. Anything but an explicit <see cref="Reads"/> does: the safe side, never retried.</summary>
    public static bool ChangesData(JsonElement config) => Text(config, "effect") != Reads;

    /// <summary>Whether the request uses the run's document in any way.</summary>
    public static bool NeedsDocument(JsonElement config) => Pieces(config).Any(p => p.StartsWith("verso.document.", StringComparison.Ordinal));

    /// <summary>Whether the document itself leaves Verso with the request.</summary>
    public static bool SendsDocument(JsonElement config) => Pieces(config).Contains(JsonDocumentTemplate.DocumentContent);

    private static IEnumerable<string> Pieces(JsonElement config) =>
        PieceRegex().Matches(Text(config, "body") + "\n" + Text(config, "header")).Select(m => m.Groups[1].Value);

    /// <summary>The same on every attempt of one step of one run and item: <c>verso-</c> + 32 hex of (execution, step, iteration).</summary>
    public static string RequestIdFor(Guid executionId, string nodeId, int iteration) =>
        "verso-" + Documents.DocumentKeys.Sha256Hex(Encoding.UTF8.GetBytes($"soap/{executionId:N}/{nodeId}/{iteration}"))[..32];

    /// <summary>The problems that can be found without data: field, code and message. Shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Code, string Message)> Check(JsonElement config)
    {
        var path = Text(config, "path");
        if (path.Length > 0 && ApiPathTemplate.Validate(path) is { } pathProblem)
        {
            yield return ("path", "config.invalid", pathProblem);
        }

        if (CheckAction(Text(config, "action")) is { } actionProblem)
        {
            yield return ("action", "config.invalid", actionProblem);
        }

        if (Text(config, "body").Length > 0)
        {
            var (_, problem) = ParseBody(config);
            if (problem is not null)
            {
                yield return ("body", problem.Code, problem.Message);
            }
        }

        var (_, headerProblem) = ParseHeader(config);
        if (headerProblem is not null)
        {
            yield return ("header", headerProblem.Code, headerProblem.Message);
        }

        if (ParseValues(Text(config, "values")).Problem is { } valuesProblem)
        {
            yield return ("values", "config.invalid", valuesProblem);
        }

        if (Text(config, "resultName") == "iteration")
        {
            yield return ("resultName", "config.invalid", "'iteration' is reserved for For each loops; choose another result name.");
        }
    }

    /// <summary>Why the SOAP action can't be sent, or null: it goes into a quoted HTTP header, so only plain characters without quotes.</summary>
    public static string? CheckAction(string action) =>
        action.Length > MaxActionLength ? $"The action is at most {MaxActionLength} characters."
        : action.Contains("{{", StringComparison.Ordinal) ? "The action is fixed text from the service's documentation: it can't hold {{ }} pieces."
        : action.Any(c => c is <= ' ' or > '~' or '"' or '\\') ? "The action can't contain spaces, quotes, backslashes or special characters. Type it without the quotes around it."
        : null;

    /// <summary>The template of the one element inside the Body.</summary>
    public static (XmlDocumentTemplate? Template, XmlTemplateProblem? Problem) ParseBody(JsonElement config)
    {
        var text = Text(config, "body");
        if (text.Length == 0)
        {
            return (null, new("xml.template_invalid", "Type the XML that goes inside the SOAP body."));
        }

        return CheckNamespaces(XmlDocumentTemplate.Parse(text, MoreReserved));
    }

    /// <summary>The template of the whole Header element around what the author typed; null without a problem when there is none.</summary>
    public static (XmlDocumentTemplate? Template, XmlTemplateProblem? Problem) ParseHeader(JsonElement config)
    {
        var text = Text(config, "header");
        if (text.Length == 0)
        {
            return (null, null);
        }

        // Parsed inside its element, on the same line, so the line numbers of a problem stay the author's. Text that closes the element and goes on is not
        // well-formed: a document has one root.
        var (template, problem) = XmlDocumentTemplate.Parse(
            $"<soap:Header xmlns:soap=\"{SoapEnvelope.NamespaceOf(Version(config))}\">{text}</soap:Header>", MoreReserved);
        return template is null ? (null, problem) : CheckNamespaces((template, null), header: true);
    }

    private static (XmlDocumentTemplate? Template, XmlTemplateProblem? Problem) CheckNamespaces((XmlDocumentTemplate? Template, XmlTemplateProblem? Problem) parsed, bool header = false)
    {
        if (parsed.Template is not { } template)
        {
            return parsed;
        }

        // Every version of the WS-Security header namespace ends in "secext" (or "secext-1.0.xsd").
        if (template.Namespaces.Any(n => n.Contains("secext", StringComparison.OrdinalIgnoreCase)))
        {
            return (null, new("soap.security_in_template",
                "A WS-Security header can't be typed here: a workflow is readable, exported and audited, so a password in it would not be secret. Sign-in comes from the API connection."));
        }

        return !header && template.RootName.LocalName == "Envelope" && template.RootName.NamespaceName is SoapEnvelope.Namespace11 or SoapEnvelope.Namespace12
            ? (null, new("soap.envelope_in_body", "Type only the element inside the SOAP body: Verso writes the Envelope, Header and Body itself."))
            : parsed;
    }

    /// <summary>One value to keep: the field it goes to, the names on the way to it, and whether it is always a list.</summary>
    public sealed record KeptValue(string Name, IReadOnlyList<string> Path, bool List);

    /// <summary>Reads the lines <c>name = Answer.path.to.element</c>; <c>[]</c> at the end always gives a list. Returns the first problem, in words for the author.</summary>
    public static (IReadOnlyList<KeptValue> Items, string? Problem) ParseValues(string? text)
    {
        var items = new List<KeptValue>();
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
                return (items, $"'{Short(line)}' needs the form name = Answer.element.");
            }

            var name = line[..equals].Trim();
            var path = line[(equals + 1)..].Trim();
            if (!NameRegex().IsMatch(name))
            {
                return (items, $"'{Short(name)}' isn't a valid field name. Use letters, digits and _, starting with a letter.");
            }

            var list = path.EndsWith("[]", StringComparison.Ordinal);
            var names = (list ? path[..^2] : path).Split('.');
            if (names.Any(n => !ElementRegex().IsMatch(n)))
            {
                return (items, $"'{name}': '{Short(path)}' isn't a path of element names, such as GetCustomerResponse.customer.name, with [] only at the end.");
            }

            if (items.Any(i => i.Name == name))
            {
                return (items, $"'{name}' is listed more than once.");
            }

            if (items.Count == MaxValues)
            {
                return (items, $"At most {MaxValues} values.");
            }

            items.Add(new(name, names, list));
        }

        return (items, null);
    }

    /// <summary>
    /// What the run keeps of an answer: the whole body element under its name, or the chosen values. An empty body gives an empty object. Null with
    /// <c>soap.answer_invalid</c> (nested too deeply) or <c>soap.answer_too_large</c> (over <see cref="MaxKeptBytes"/>).
    /// </summary>
    public static (JsonObject? Kept, string? Problem) Keep(XElement? content, IReadOnlyList<KeptValue> values)
    {
        var whole = new JsonObject();
        if (content is not null)
        {
            if (!RecordParser.TryReadElement(content, out var element))
            {
                return (null, "soap.answer_invalid");
            }

            whole[content.Name.LocalName] = element;
        }

        var kept = whole;
        if (values.Count > 0)
        {
            kept = [];
            foreach (var value in values)
            {
                JsonNode? node = whole;
                foreach (var name in value.Path)
                {
                    node = node is JsonObject group && group.TryGetPropertyValue(name, out var next) ? next : null;
                }

                kept[value.Name] = !value.List ? node?.DeepClone() : node switch
                {
                    null => new JsonArray(),
                    JsonArray => node.DeepClone(),
                    _ => new JsonArray(node.DeepClone()),
                };
            }
        }

        return Encoding.UTF8.GetByteCount(kept.ToJsonString()) > MaxKeptBytes ? (null, "soap.answer_too_large") : (kept, null);
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PieceRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{0,49}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    /// <summary>An element name, an attribute as <c>@name</c>, or <c>#text</c>.</summary>
    [GeneratedRegex(@"^(#text|@?[\p{L}_][\p{L}\p{N}_\-]{0,99})\z", RegexOptions.CultureInvariant)]
    private static partial Regex ElementRegex();
}
