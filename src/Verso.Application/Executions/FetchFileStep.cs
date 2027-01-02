using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Uploads;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>What the steps that fetch one file during a run have in common: Get SharePoint file (ADR 0097), Get Azure Blob file (ADR 0098) and Get S3 file (ADR 0099).</summary>
public static class FetchFileStep
{
    public const string Found = "found";
    public const string NotFound = "not-found";
    public const string Failed = "failed";

    /// <summary>The start of the step's failure codes, such as <c>s3</c>.</summary>
    internal static string CodePrefix(string nodeType) => nodeType switch
    {
        Workflows.NodeCatalog.GetAzureBlobFile => "azureblob",
        Workflows.NodeCatalog.GetS3File => "s3",
        _ => "sharepoint",
    };

    /// <summary>Whether the file may be a PDF, which becomes the run's current document.</summary>
    internal static bool MayBePdf(IReadOnlyList<UploadType> types) => types.Any(t => t.ContentType == Domain.Documents.Document.PdfContentType);

    /// <summary>What the run's data gets under the step's result name, without the file's text.</summary>
    internal static JsonObject Reference(string name, long size, string contentType, string modifiedAt) =>
        new() { ["name"] = name, ["size"] = size, ["contentType"] = contentType, ["modifiedAt"] = modifiedAt };

    internal static string Time(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

/// <summary>A fetched file: checked, its bytes in memory.</summary>
public sealed record FetchedRunFile(string Name, UploadType Type, byte[] Content, DateTimeOffset Modified);

/// <summary>What a fetch gave: the file, or why it was refused (type, size, ...), or neither when there is no such file.</summary>
public sealed record FileFetchResult(FetchedRunFile? File, UploadProblem? Refused = null)
{
    internal static FileFetchResult Refuse(string code, string message) => new(null, new UploadProblem(code, message));

    internal static FileFetchResult WrongType() => Refuse("upload.type_not_allowed", "This kind of file is not accepted here.");

    internal static FileFetchResult TooLarge() => Refuse("upload.too_large", "The file is larger than this step accepts.");

    /// <summary>The downloaded file, unless its content is refused; null bytes are a file over the limit.</summary>
    internal static FileFetchResult Downloaded(string name, UploadType type, byte[]? content, DateTimeOffset modified, IReadOnlyList<UploadType> types) =>
        content is null ? TooLarge()
        : UploadRules.Check(name, content, types) is { } problem ? new(null, problem)
        : new(new FetchedRunFile(name, type, content, modified));
}

/// <summary>
/// The path of a step that fetches one file (ADR 0097, ADR 0098, ADR 0099): folders and a file name with <c>{{data.path}}</c> pieces. A piece is one part of a name: a
/// value with a slash, or anything else the storage doesn't allow in names, is refused, so data can never add a folder. The client encodes the finished parts
/// one by one. Each storage has its own rules and wording.
/// </summary>
/// <param name="CodePrefix">The start of the issue codes, such as <c>sharepoint</c>.</param>
/// <param name="IsNameText">Whether a value holds only characters a name may have.</param>
/// <param name="IsValidPath">Whether a finished path can be asked for.</param>
/// <param name="Help">What to enter, shown for a template that can't be used.</param>
/// <param name="BadCharacter">What is wrong with a value that can't be in a name.</param>
public sealed record FilePathTemplate(string CodePrefix, Func<string, bool> IsNameText, Func<string, bool> IsValidPath, string Help, string BadCharacter)
{
    public const int MaxLength = 400;

    /// <summary>The template without surrounding spaces and slashes: it always starts at the top. Only slashes stay as they are, and are refused.</summary>
    public static string Normalise(string? template)
    {
        var text = (template ?? "").Trim();
        return text.Trim('/') is { Length: > 0 } path ? path : text;
    }

    /// <summary>Why the (normalised) template can't be used, or null when it can.</summary>
    public string? Validate(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Length > MaxLength)
        {
            return $"The path is at most {MaxLength} characters.";
        }

        var (pieces, problem) = Split(template);
        if (problem is not null)
        {
            return problem;
        }

        foreach (var (_, dataPath) in pieces.Where(p => p.IsPath))
        {
            if (!DataPath.IsValid(dataPath))
            {
                return $"'{Short(dataPath)}' inside {{{{ }}}} isn't a valid data path (such as customer.number).";
            }
        }

        var filled = string.Concat(pieces.Select(p => p.IsPath ? "x" : p.Text));
        return IsValidPath(filled) && ApiFetchStep.IsValidText(filled) ? null : Help;
    }

    /// <summary>The path for <paramref name="data"/>. Issues (code, message, field) name the data path, never a value.</summary>
    public (string? Path, IReadOnlyList<object> Issues) Resolve(string template, JsonElement data)
    {
        var issues = new List<object>();
        var path = new StringBuilder();
        foreach (var (isPath, text) in Split(template).Pieces)
        {
            if (!isPath)
            {
                path.Append(text);
            }
            else if (!DataPath.IsValid(text) || !DataPath.TryResolve(data, text, out var value))
            {
                issues.Add(new { code = CodePrefix + ".value_missing", message = $"The path needs a value, but '{Short(text)}' is missing or null in the data.", field = text });
            }
            else if (ApiFetchStep.ScalarText(value) is not { } scalar)
            {
                issues.Add(new { code = CodePrefix + ".value_invalid", message = $"'{Short(text)}' can't go in the path; only text, a number or true/false can.", field = text });
            }
            else if (scalar.Trim().Length == 0 || !IsNameText(scalar) || !ApiFetchStep.IsValidText(scalar))
            {
                issues.Add(new { code = CodePrefix + ".value_invalid", message = $"'{Short(text)}' is empty or holds {BadCharacter}.", field = text });
            }
            else
            {
                path.Append(scalar);
            }
        }

        var resolved = path.ToString();
        if (issues.Count == 0 && !IsValidPath(resolved))
        {
            issues.Add(new { code = CodePrefix + ".value_invalid", message = $"With the values filled in, the path has a . or .. part or is longer than {MaxLength} characters.", field = "path" });
        }

        return issues.Count == 0 ? (resolved, issues) : (null, issues);
    }

    private static (List<(bool IsPath, string Text)> Pieces, string? Problem) Split(string template)
    {
        var pieces = new List<(bool, string)>();
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf("{{", i, StringComparison.Ordinal);
            var text = open < 0 ? template[i..] : template[i..open];
            if (text.Contains("}}", StringComparison.Ordinal))
            {
                return (pieces, "A }} in the path has no opening {{.");
            }

            if (text.Length > 0)
            {
                pieces.Add((false, text));
            }

            if (open < 0)
            {
                break;
            }

            var close = template.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                return (pieces, "A {{ in the path has no closing }}.");
            }

            pieces.Add((true, template[(open + 2)..close].Trim()));
            i = close + 2;
        }

        return (pieces, null);
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
