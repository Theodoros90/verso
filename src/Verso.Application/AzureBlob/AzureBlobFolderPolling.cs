using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.CloudFiles;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Uploads;
using Verso.Application.Workflows;
using Verso.Domain.Ingestion;

namespace Verso.Application.AzureBlob;

/// <summary>The settings of an Azure Blob input (ADR 0098), read from its config.</summary>
public sealed record AzureBlobInputSettings(
    string Connection, string Container, string Folder, bool Subfolders, string Pattern, string Accept, string MaxSize, TimeSpan Interval, bool RunExisting, bool RunChanged)
    : CloudFolderSettings(Connection, Container, Folder, Subfolders, Pattern, Accept, MaxSize, Interval, RunExisting, RunChanged)
{
    public static AzureBlobInputSettings Parse(JsonElement config) => new(
        Text(config, "connection"), Text(config, "container"), Text(config, "folder").Trim('/'), Flag(config, "subfolders"),
        Text(config, "pattern"), Text(config, "accept"), Text(config, "maxSize"), IntervalOf(config),
        Text(config, "existing") == ExistingRun, Text(config, "changed") == ChangedRunAgain);

    public override IEnumerable<(string Field, string Message)> Problems()
    {
        foreach (var problem in AzureBlobRules.SourceProblems(Container, Accept))
        {
            yield return problem;
        }

        if (!AzureBlobRules.IsValidFolder(Folder))
        {
            yield return ("folder", "Enter a folder inside the container such as inbound/loans, or leave it empty for the top of the container. No . or .. parts.");
        }

        if (!AzureBlobRules.IsValidPattern(Pattern))
        {
            yield return ("pattern", "A file pattern such as *.pdf, with the wildcards * and ?.");
        }
    }
}

/// <summary>The Worker's Azure Blob input settings (section <c>AzureBlobInput</c>).</summary>
public sealed class AzureBlobInputOptions : CloudInputOptions
{
    public const string Section = "AzureBlobInput";
}

/// <summary>The identity recorded on runs started from an Azure Blob input.</summary>
public sealed class AzureBlobInputUser : ICurrentUser
{
    public const string ActorId = "verso.azure-blob-folder";
    public const string ActorName = "Azure Blob Storage";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>The Azure Blob input's poll (ADR 0098, point 3); see <see cref="CloudFolderPolling{TSettings, TWatch, TItem}"/>.</summary>
public sealed class AzureBlobFolderPolling(
    IVersoDbContext db, ISecretProtector secrets, IAzureBlobClient client, AzureBlobInputOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
    : CloudFolderPolling<AzureBlobInputSettings, AzureBlobWatch, AzureBlobItem>(db, Kind, options, new AzureBlobInputUser(), jobs, clock, loggers)
{
    /// <summary>The run data's key for where the file came from.</summary>
    public const string DataKey = "azureBlob";

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, started }</c> per check that started runs: counts only.</summary>
        public const string FilesReceived = "AzureBlobFilesReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: a file that started no run.</summary>
        public const string FileRejected = "AzureBlobFileRejected";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed check of an outage.</summary>
        public const string PollFailed = "AzureBlobPollFailed";
    }

    private static readonly CloudInputKind Kind =
        new(NodeCatalog.AzureBlobFolder, "azureblob", DataKey, "Azure Blob", Actions.FilesReceived, Actions.FileRejected, Actions.PollFailed);

    private readonly IVersoDbContext _db = db;

    protected override DbSet<AzureBlobWatch> Watches => _db.AzureBlobWatches;
    protected override DbSet<AzureBlobItem> Items => _db.AzureBlobItems;

    protected override AzureBlobInputSettings Parse(JsonElement config) => AzureBlobInputSettings.Parse(config);

    protected override AzureBlobWatch NewWatch(Guid workflowId, string nodeId, string workflowKey, string connectionKey) => AzureBlobWatch.Start(workflowId, nodeId, workflowKey, connectionKey);

    protected override AzureBlobItem NewItem(Guid workflowId, string nodeId, string itemKey, string version, CloudFileState state, DateTimeOffset now) =>
        AzureBlobItem.Record(workflowId, nodeId, itemKey, version, state, now);

    protected override async Task<CloudFolder> OpenAsync(AzureBlobInputSettings settings, CancellationToken ct)
    {
        var connection = await _db.AzureBlobConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        var session = await client.OpenAsync(AzureBlobConnectionChecks.Settings(connection, secrets, settings.Container), ct);
        return new CloudFolder(
            connection!.Account,
            async (max, token) => await session.ListAsync(settings.Container, settings.Folder, settings.Subfolders, max, token),
            (file, max, token) => session.ReadAsync(settings.Container, (AzureBlobFile)file, max, token),
            session);
    }

    protected override string? Unsupported(CloudFile file) =>
        !AzureBlobRules.IsAddressable(file.Name) ? "azureblob.name_unsupported"
        : file is AzureBlobFile { IsBlockBlob: false } ? "azureblob.kind_unsupported"
        : null;

    protected override bool ConcernsOneFile(string code) =>
        code is "azureblob.access_denied" or "azureblob.content_mismatch" or "azureblob.archived" or "azureblob.file_unreadable";

    protected override JsonObject Source(string account, AzureBlobInputSettings settings, CloudFile file) => new()
    {
        ["account"] = account,
        ["container"] = settings.Container,
        ["folder"] = file.Folder,
        ["name"] = file.FileName,
        ["modifiedAt"] = FetchFileStep.Time(file.Modified),
    };

    protected override Upload Stage(Guid workflowId, string fileName, UploadType type, byte[] content, string sha256, string actorId, DateTimeOffset now, string nodeId) =>
        Upload.StageAzureBlob(workflowId, fileName, type.Extension, type.ContentType, content, sha256, actorId, now, nodeId);

    protected override CloudStorageException Failure(string code) => new AzureBlobException(code);
}
