using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Uploads;
using Verso.Rendering.Binding;

namespace Verso.Application.SharePoint;

/// <summary>The settings of a Get SharePoint file step (ADR 0097, stage 2), read from its config.</summary>
public sealed record SharePointFileSettings(string Connection, string Site, string Library, string Path, string Accept, string MaxSize, string ResultName)
{
    public const string Found = "found";
    public const string NotFound = "not-found";
    public const string Failed = "failed";

    public static SharePointFileSettings Parse(JsonElement config) => new(
        Text(config, "connection"), SharePointRules.NormaliseSite(Text(config, "site")) ?? Text(config, "site"), Text(config, "library"), SharePointPathTemplate.Normalise(Text(config, "path")),
        Text(config, "accept"), Text(config, "maxSize"), Text(config, "resultName"));

    /// <summary>The design-time problems of the step, as (setting, message). Empty required settings are the schema's to report.</summary>
    public IEnumerable<(string Field, string Message)> Problems()
    {
        foreach (var problem in SharePointRules.SourceProblems(Site, Library, Accept))
        {
            yield return problem;
        }

        if (Path.Length > 0 && SharePointPathTemplate.Validate(Path) is { } pathProblem)
        {
            yield return ("path", pathProblem);
        }
    }

    public IReadOnlyList<UploadType> Types => UploadRules.ParseAccept(Accept);

    /// <summary>Whether the file may be a PDF, which becomes the run's current document.</summary>
    public bool MayBePdf => Types.Any(t => t.ContentType == Domain.Documents.Document.PdfContentType);

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>
/// The path of a Get SharePoint file step: folders and a file name with <c>{{data.path}}</c> pieces. A piece is one part of a name: a value with a slash, or
/// anything else SharePoint doesn't allow in names, is refused, so data can never add a folder. The client encodes the finished parts one by one.
/// </summary>
public static class SharePointPathTemplate
{
    public const int MaxLength = SharePointRules.MaxFolderLength;

    /// <summary>The template without surrounding spaces and slashes: it always starts at the top of the library. Only slashes stay as they are, and are refused.</summary>
    public static string Normalise(string? template)
    {
        var text = (template ?? "").Trim();
        return text.Trim('/') is { Length: > 0 } path ? path : text;
    }

    /// <summary>Why the (normalised) template can't be used, or null when it can.</summary>
    public static string? Validate(string template)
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
        return SharePointRules.IsValidPath(filled) && ApiFetchStep.IsValidText(filled)
            ? null
            : "Enter the folders and the file name inside the library, such as Contracts/{{loan.number}}.pdf. No empty, . or .. parts, and none of \" * : < > ? \\ |.";
    }

    /// <summary>The path for <paramref name="data"/>. Issues (code, message, field) name the data path, never a value.</summary>
    public static (string? Path, IReadOnlyList<object> Issues) Resolve(string template, JsonElement data)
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
                issues.Add(new { code = "sharepoint.value_missing", message = $"The path needs a value, but '{Short(text)}' is missing or null in the data.", field = text });
            }
            else if (ApiFetchStep.ScalarText(value) is not { } scalar)
            {
                issues.Add(new { code = "sharepoint.value_invalid", message = $"'{Short(text)}' can't go in the path; only text, a number or true/false can.", field = text });
            }
            else if (scalar.Trim().Length == 0 || !SharePointRules.IsNameText(scalar) || !ApiFetchStep.IsValidText(scalar))
            {
                issues.Add(new { code = "sharepoint.value_invalid", message = $"'{Short(text)}' is empty or holds a character that can't be in a SharePoint name (\" * : < > ? / \\ |).", field = text });
            }
            else
            {
                path.Append(scalar);
            }
        }

        var resolved = path.ToString();
        if (issues.Count == 0 && !SharePointRules.IsValidPath(resolved))
        {
            issues.Add(new { code = "sharepoint.value_invalid", message = $"With the values filled in, the path has a . or .. part or is longer than {MaxLength} characters.", field = "path" });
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

/// <summary>One file to fetch. <see cref="Path"/> is the finished path inside the library.</summary>
public sealed record SharePointFileRequest(string Connection, string Site, string Library, string Path, IReadOnlyList<UploadType> Types, long MaxBytes);

/// <summary>A fetched file: checked, its bytes in memory.</summary>
public sealed record SharePointFetchedFile(string Name, UploadType Type, byte[] Content, DateTimeOffset Modified);

/// <summary>What a fetch gave: the file, or why it was refused (type, size, malware), or neither when there is no such file.</summary>
public sealed record SharePointFetchResult(SharePointFetchedFile? File, UploadProblem? Refused = null);

/// <summary>Fetches one file from SharePoint for a run. Problems with the connection or the service are <see cref="SharePointException"/>.</summary>
public interface ISharePointFileFetch
{
    Task<SharePointFetchResult> RunAsync(SharePointFileRequest request, CancellationToken ct);
}

/// <summary>
/// The Get SharePoint file step's fetch (ADR 0097, stage 2; Worker only): checks the connection, its reading switch and its sites before the secret is
/// decrypted, finds the file by its path and checks it as the folder input does. A file of the wrong type or size, or one Microsoft marks as malware, is
/// never downloaded.
/// </summary>
public sealed class SharePointFileFetch(IVersoDbContext db, ISecretProtector secrets, ISharePointClient client) : ISharePointFileFetch
{
    public async Task<SharePointFetchResult> RunAsync(SharePointFileRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == request.Connection, ct);
        var settings = SharePointConnectionChecks.Settings(connection, secrets, request.Site);
        await using var session = await client.OpenAsync(settings, ct);
        if (await session.FindFileAsync(request.Site, request.Library, request.Path, ct) is not { } file)
        {
            return new SharePointFetchResult(null);
        }

        var type = UploadRules.Match(file.Name, request.Types);
        if (file.Malware)
        {
            return Refuse("file.malware", "Microsoft marked the file as malware.");
        }

        if (type is null)
        {
            return Refuse("upload.type_not_allowed", "This kind of file is not accepted here.");
        }

        if (file.Size > request.MaxBytes)
        {
            return TooLarge();
        }

        byte[]? content;
        try
        {
            content = await session.ReadAsync(file, request.MaxBytes, ct);
        }
        catch (SharePointException ex) when (ex.Code == "sharepoint.file_not_found")
        {
            return new SharePointFetchResult(null); // removed since it was found
        }

        if (content is null)
        {
            return TooLarge();
        }

        return UploadRules.Check(file.Name, content, request.Types) is { } problem
            ? new SharePointFetchResult(null, problem)
            : new SharePointFetchResult(new SharePointFetchedFile(file.Name, type, content, file.Modified));

        static SharePointFetchResult Refuse(string code, string message) => new(null, new UploadProblem(code, message));
        static SharePointFetchResult TooLarge() => Refuse("upload.too_large", "The file is larger than this step accepts.");
    }

    /// <summary>What the run's data gets under the step's result name, without the file's text.</summary>
    internal static JsonObject Reference(string name, long size, string contentType, string modifiedAt) =>
        new() { ["name"] = name, ["size"] = size, ["contentType"] = contentType, ["modifiedAt"] = modifiedAt };

    internal static string Time(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
