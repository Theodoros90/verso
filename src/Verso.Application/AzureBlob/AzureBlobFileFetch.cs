using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Uploads;

namespace Verso.Application.AzureBlob;

/// <summary>The settings of a Get Azure Blob file step (ADR 0098, stage 2), read from its config.</summary>
public sealed record AzureBlobFileSettings(string Connection, string Container, string Path, string Accept, string MaxSize, string ResultName)
{
    /// <summary>The path of the file inside the container. Capitals matter, as they do in Azure.</summary>
    public static readonly FilePathTemplate PathTemplate = new("azureblob", AzureBlobRules.IsNameText, AzureBlobRules.IsValidPath,
        "Enter the folders and the file name inside the container, such as contracts/{{loan.number}}.pdf. No empty, . or .. parts, and no \\.",
        "a character that can't be in one part of a file's name (/ or \\)");

    public static AzureBlobFileSettings Parse(JsonElement config) => new(
        Text(config, "connection"), Text(config, "container"), FilePathTemplate.Normalise(Text(config, "path")), Text(config, "accept"), Text(config, "maxSize"), Text(config, "resultName"));

    /// <summary>The design-time problems of the step, as (setting, message). Empty required settings are the schema's to report.</summary>
    public IEnumerable<(string Field, string Message)> Problems()
    {
        foreach (var problem in AzureBlobRules.SourceProblems(Container, Accept))
        {
            yield return problem;
        }

        if (Path.Length > 0 && PathTemplate.Validate(Path) is { } pathProblem)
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

/// <summary>One file to fetch. <see cref="Path"/> is the file's finished whole name inside the container.</summary>
public sealed record AzureBlobFileRequest(string Connection, string Container, string Path, IReadOnlyList<UploadType> Types, long MaxBytes);

/// <summary>Fetches one file from Azure Blob Storage for a run. Problems with the connection or the service are <see cref="AzureBlobException"/>.</summary>
public interface IAzureBlobFileFetch
{
    Task<FileFetchResult> RunAsync(AzureBlobFileRequest request, CancellationToken ct);
}

/// <summary>
/// The Get Azure Blob file step's fetch (ADR 0098, stage 2; Worker only): checks the connection, its reading switch and its containers before the secret is
/// decrypted, finds the file by its name and checks it as the input does. An archived file, one that isn't a block blob and one of the wrong type or size are
/// never downloaded.
/// </summary>
public sealed class AzureBlobFileFetch(IVersoDbContext db, ISecretProtector secrets, IAzureBlobClient client) : IAzureBlobFileFetch
{
    public async Task<FileFetchResult> RunAsync(AzureBlobFileRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = await db.AzureBlobConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == request.Connection, ct);
        await using var session = await client.OpenAsync(AzureBlobConnectionChecks.Settings(connection, secrets, request.Container), ct);
        if (await session.FindAsync(request.Container, request.Path, ct) is not { } file)
        {
            return new FileFetchResult(null);
        }

        if (!file.IsBlockBlob)
        {
            return Refuse("azureblob.kind_unsupported");
        }

        if (file.Archived)
        {
            return Refuse("azureblob.archived");
        }

        if (UploadRules.Match(file.FileName, request.Types) is not { } type)
        {
            return FileFetchResult.WrongType();
        }

        if (file.Size > request.MaxBytes)
        {
            return FileFetchResult.TooLarge();
        }

        try
        {
            var content = await session.ReadAsync(request.Container, file, request.MaxBytes, ct);
            return FileFetchResult.Downloaded(file.FileName, type, content, file.Modified, request.Types);
        }
        catch (AzureBlobException ex) when (ex.Code == "azureblob.file_not_found")
        {
            return new FileFetchResult(null); // removed since it was found
        }
        catch (AzureBlobException ex) when (ex.Code == "azureblob.archived")
        {
            return Refuse(ex.Code); // archived since, or the listing didn't say so
        }

        static FileFetchResult Refuse(string code) => FileFetchResult.Refuse(code, AzureBlobMessages.For(code));
    }
}
