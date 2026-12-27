using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Deliver via API step (ADR 0041; methods, custom JSON and form uploads ADR 0081). An empty <c>connection</c> keeps the step simulated (every step saved before). No message
/// here contains a data value: only data paths and the names of rules.
/// </summary>
public static partial class DeliverApiStep
{
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string BodyDocument = "document";
    public const string BodyData = "data";
    public const string BodyDocumentAndData = "document-and-data";
    public const string BodyJson = "json";
    public const string BodyForm = "form";
    public const string BodyNone = "none";
    public const string MethodPost = "POST";
    public const string MethodDelete = "DELETE";
    public const string DefaultFilePart = "file";
    public const string PartNamePattern = @"^[A-Za-z0-9_.\-\[\]]{1,64}$";
    public const int MaxFormFields = 30;
    public const int MaxFormTextLength = 8000;
    public const int DefaultMaxResponseKB = 64;
    public const int DefaultTimeoutSeconds = 30;

    public static readonly IReadOnlyDictionary<string, string> Bodies = new Dictionary<string, string>
    {
        [BodyDocument] = "The generated document",
        [BodyData] = "Data as JSON",
        [BodyDocumentAndData] = "Document and data as JSON",
        [BodyJson] = "JSON of my own",
        [BodyForm] = "Form upload (multipart) with the document",
        [BodyNone] = "Nothing (no body)",
    };

    public static readonly IReadOnlyDictionary<string, string> Methods = new Dictionary<string, string>
    {
        [MethodPost] = "POST (add)",
        ["PUT"] = "PUT (replace)",
        ["PATCH"] = "PATCH (change)",
        [MethodDelete] = "DELETE (remove, sends no body)",
    };

    public static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    public static int Number(JsonElement config, string name, int fallback) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    /// <summary>The API connection key, or empty for a simulated step.</summary>
    public static string Connection(JsonElement config) => Text(config, "connection");

    public static bool IsReal(JsonElement config) => Connection(config).Length > 0;

    /// <summary>The HTTP method; POST for a step saved before there was a choice.</summary>
    public static string Method(JsonElement config) => Text(config, "method") is { Length: > 0 } method && Methods.ContainsKey(method) ? method : MethodPost;

    /// <summary>The body kind; anything not known is the document (the default). A DELETE never has a body, whatever the setting says.</summary>
    public static string Body(JsonElement config) =>
        Method(config) == MethodDelete ? BodyNone : Text(config, "body") is { Length: > 0 } body && Bodies.ContainsKey(body) ? body : BodyDocument;

    /// <summary>Whether the step needs the run's document: as the body or a part of it, or because its own JSON or form fields use a <c>verso.document.</c> value.</summary>
    public static bool NeedsDocument(JsonElement config) =>
        Body(config) is BodyDocument or BodyDocumentAndData or BodyForm
        || (Body(config) == BodyJson && Pieces(Text(config, "json")).Any(p => p.StartsWith("verso.document.", StringComparison.Ordinal)));

    /// <summary>Whether the document itself leaves Verso with this request.</summary>
    public static bool SendsDocument(JsonElement config) =>
        Body(config) is BodyDocument or BodyDocumentAndData or BodyForm
        || (Body(config) == BodyJson && Pieces(Text(config, "json")).Contains(JsonDocumentTemplate.DocumentContent));

    /// <summary>The data paths the step's own JSON or form fields use; none for the other bodies.</summary>
    public static IReadOnlyList<string> BodyPaths(JsonElement config) => Body(config) switch
    {
        BodyJson => Pieces(Text(config, "json")),
        BodyForm => Pieces(Text(config, "formFields")),
        _ => [],
    };

    private static List<string> Pieces(string text) => [.. PieceRegex().Matches(text).Select(m => m.Groups[1].Value)];

    /// <summary>The name of the form part that holds the document.</summary>
    public static string FilePart(JsonElement config) => Text(config, "filePart") is { Length: > 0 } name ? name : DefaultFilePart;

    /// <summary>
    /// Reads the form fields: one <c>name = text</c> per line, blank lines ignored; the text may hold <c>{{path}}</c> pieces, and a name may repeat (as in an
    /// HTML form). Returns the first problem found, in words for the person writing the step.
    /// </summary>
    public static (IReadOnlyList<(string Name, string Template)> Items, string? Problem) ParseForm(string? text)
    {
        var items = new List<(string, string)>();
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
                return (items, $"'{Short(line)}' needs the form name = text.");
            }

            var name = line[..equals].Trim();
            var template = line[(equals + 1)..].Trim();
            if (!PartNameRegex().IsMatch(name))
            {
                return (items, $"'{Short(name)}' isn't a valid form field name. Use letters, digits and _ . - [ ].");
            }

            foreach (var path in Pieces(template))
            {
                if (path.StartsWith("verso.", StringComparison.Ordinal) ? !MetadataFileStep.ReservedNames.Contains(path) : !DataPath.IsValid(path))
                {
                    return (items, $"Form field '{name}': '{Short(path)}' isn't a valid data path (such as customer.id).");
                }
            }

            var rest = PieceRegex().Replace(template, "");
            if (rest.Contains("{{", StringComparison.Ordinal) || rest.Contains("}}", StringComparison.Ordinal))
            {
                return (items, $"Form field '{name}' has a {{{{ or }}}} without its other half.");
            }

            if (items.Count == MaxFormFields)
            {
                return (items, $"At most {MaxFormFields} form fields.");
            }

            items.Add((name, template));
        }

        return (items, null);
    }

    /// <summary>The form fields filled in from the data. Issues (code, message, field), never a value: a missing or null value, or one that isn't plain text, a number or true/false.</summary>
    public static (IReadOnlyList<(string Name, string Value)> Fields, IReadOnlyList<object> Issues) ResolveForm(
        IReadOnlyList<(string Name, string Template)> items, JsonElement data, IReadOnlyDictionary<string, string> reserved)
    {
        var fields = new List<(string, string)>();
        var issues = new List<object>();
        foreach (var (name, template) in items)
        {
            fields.Add((name, PieceRegex().Replace(template, match =>
            {
                var path = match.Groups[1].Value;
                if (path.StartsWith("verso.", StringComparison.Ordinal) && reserved.TryGetValue(path, out var known))
                {
                    return known;
                }

                if (!DataPath.TryResolve(data, path, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    issues.Add(new { code = "deliver.value_missing", message = $"Form field '{name}' has no value: '{Short(path)}' is missing or null in the data.", field = path });
                    return "";
                }

                if (ApiFetchStep.ScalarText(value) is not { } text || !ApiFetchStep.IsValidText(text))
                {
                    issues.Add(new { code = "deliver.value_invalid", message = $"Form field '{name}': '{Short(path)}' can't be sent; only text, a number or true/false can.", field = path });
                    return "";
                }

                return text;
            })));
        }

        return (fields, issues);
    }

    /// <summary>
    /// A <c>multipart/form-data</c> body (RFC 7578) as browsers write it: the fields first, then the document. The boundary comes from the idempotency key, so
    /// an operator's retry sends the same bytes. Part names are checked by <see cref="ParseForm"/>; quotes and line breaks in the file name are percent-encoded.
    /// </summary>
    public static (byte[] Body, string ContentType) Multipart(
        IReadOnlyList<(string Name, string Value)> fields, string filePart, string fileName, string fileType, byte[] file, string boundary)
    {
        using var body = new MemoryStream(file.Length + 4096);
        void Write(string text) => body.Write(Encoding.UTF8.GetBytes(text));
        foreach (var (name, value) in fields)
        {
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n");
        }

        var safeName = fileName.Replace("\"", "%22", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"{filePart}\"; filename=\"{safeName}\"\r\nContent-Type: {fileType}\r\n\r\n");
        body.Write(file);
        Write($"\r\n--{boundary}--\r\n");
        return (body.ToArray(), $"multipart/form-data; boundary={boundary}");
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PieceRegex();

    [GeneratedRegex(PartNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex PartNameRegex();

    public static bool SendsData(string body) => body is BodyData or BodyDocumentAndData;

    /// <summary>The header value, the same on every attempt of one step of one run and item: <c>verso-</c> + 32 hex of (execution, step, iteration).</summary>
    public static string IdempotencyKey(Guid executionId, string nodeId, int iteration) =>
        "verso-" + Documents.DocumentKeys.Sha256Hex(Encoding.UTF8.GetBytes($"deliver/{executionId:N}/{nodeId}/{iteration}"))[..32];
}
