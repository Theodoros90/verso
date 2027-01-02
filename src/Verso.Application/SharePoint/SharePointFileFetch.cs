using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Uploads;

namespace Verso.Application.SharePoint;

/// <summary>The settings of a Get SharePoint file step (ADR 0097, stage 2), read from its config.</summary>
public sealed record SharePointFileSettings(string Connection, string Site, string Library, string Path, string Accept, string MaxSize, string ResultName)
{
    public static SharePointFileSettings Parse(JsonElement config) => new(
        Text(config, "connection"), SharePointRules.NormaliseSite(Text(config, "site")) ?? Text(config, "site"), Text(config, "library"), FilePathTemplate.Normalise(Text(config, "path")),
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
    public bool MayBePdf => FetchFileStep.MayBePdf(Types);

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}

/// <summary>The path of a Get SharePoint file step.</summary>
public static class SharePointPathTemplate
{
    private static readonly FilePathTemplate Template = new("sharepoint", SharePointRules.IsNameText, SharePointRules.IsValidPath,
        "Enter the folders and the file name inside the library, such as Contracts/{{loan.number}}.pdf. No empty, . or .. parts, and none of \" * : < > ? \\ |.",
        "a character that can't be in a SharePoint name (\" * : < > ? / \\ |)");

    public static string? Validate(string template) => Template.Validate(template);

    public static (string? Path, IReadOnlyList<object> Issues) Resolve(string template, JsonElement data) => Template.Resolve(template, data);
}

/// <summary>One file to fetch. <see cref="Path"/> is the finished path inside the library.</summary>
public sealed record SharePointFileRequest(string Connection, string Site, string Library, string Path, IReadOnlyList<UploadType> Types, long MaxBytes);

/// <summary>Fetches one file from SharePoint for a run. Problems with the connection or the service are <see cref="SharePointException"/>.</summary>
public interface ISharePointFileFetch
{
    Task<FileFetchResult> RunAsync(SharePointFileRequest request, CancellationToken ct);
}

/// <summary>
/// The Get SharePoint file step's fetch (ADR 0097, stage 2; Worker only): checks the connection, its reading switch and its sites before the secret is
/// decrypted, finds the file by its path and checks it as the folder input does. A file of the wrong type or size, or one Microsoft marks as malware, is
/// never downloaded.
/// </summary>
public sealed class SharePointFileFetch(IVersoDbContext db, ISecretProtector secrets, ISharePointClient client) : ISharePointFileFetch
{
    public async Task<FileFetchResult> RunAsync(SharePointFileRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == request.Connection, ct);
        var settings = SharePointConnectionChecks.Settings(connection, secrets, request.Site);
        await using var session = await client.OpenAsync(settings, ct);
        if (await session.FindFileAsync(request.Site, request.Library, request.Path, ct) is not { } file)
        {
            return new FileFetchResult(null);
        }

        var type = UploadRules.Match(file.Name, request.Types);
        if (file.Malware)
        {
            return FileFetchResult.Refuse("file.malware", "Microsoft marked the file as malware.");
        }

        if (type is null)
        {
            return FileFetchResult.WrongType();
        }

        if (file.Size > request.MaxBytes)
        {
            return FileFetchResult.TooLarge();
        }

        byte[]? content;
        try
        {
            content = await session.ReadAsync(file, request.MaxBytes, ct);
        }
        catch (SharePointException ex) when (ex.Code == "sharepoint.file_not_found")
        {
            return new FileFetchResult(null); // removed since it was found
        }

        return FileFetchResult.Downloaded(file.Name, type, content, file.Modified, request.Types);
    }
}
