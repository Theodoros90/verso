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

namespace Verso.Application.S3;

/// <summary>The settings of an Amazon S3 input (ADR 0099), read from its config. <see cref="CloudFolderSettings.Container"/> is the bucket.</summary>
public sealed record S3InputSettings(
    string Connection, string Container, string Folder, bool Subfolders, string Pattern, string Accept, string MaxSize, TimeSpan Interval, bool RunExisting, bool RunChanged)
    : CloudFolderSettings(Connection, Container, Folder, Subfolders, Pattern, Accept, MaxSize, Interval, RunExisting, RunChanged)
{
    public static S3InputSettings Parse(JsonElement config) => new(
        Text(config, "connection"), Text(config, "bucket"), Text(config, "folder").Trim('/'), Flag(config, "subfolders"),
        Text(config, "pattern"), Text(config, "accept"), Text(config, "maxSize"), IntervalOf(config),
        Text(config, "existing") == ExistingRun, Text(config, "changed") == ChangedRunAgain);

    public override IEnumerable<(string Field, string Message)> Problems()
    {
        foreach (var problem in S3Rules.SourceProblems(Container, Accept))
        {
            yield return problem;
        }

        if (!S3Rules.IsValidFolder(Folder))
        {
            yield return ("folder", "Enter a folder inside the bucket such as inbound/loans, or leave it empty for the top of the bucket. No . or .. parts.");
        }

        if (!S3Rules.IsValidPattern(Pattern))
        {
            yield return ("pattern", "A file pattern such as *.pdf, with the wildcards * and ?.");
        }
    }
}

/// <summary>The Worker's Amazon S3 input settings (section <c>S3Input</c>).</summary>
public sealed class S3InputOptions : CloudInputOptions
{
    public const string Section = "S3Input";
}

/// <summary>The identity recorded on runs started from an Amazon S3 input.</summary>
public sealed class S3InputUser : ICurrentUser
{
    public const string ActorId = "verso.s3-folder";
    public const string ActorName = "Amazon S3";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>The Amazon S3 input's poll (ADR 0099, point 3); see <see cref="CloudFolderPolling{TSettings, TWatch, TItem}"/>.</summary>
public sealed class S3FolderPolling(
    IVersoDbContext db, ISecretProtector secrets, IS3Client client, S3InputOptions options, IExecutionJobs jobs, TimeProvider clock, ILoggerFactory loggers)
    : CloudFolderPolling<S3InputSettings, S3Watch, S3Item>(db, Kind, options, new S3InputUser(), jobs, clock, loggers)
{
    /// <summary>The run data's key for where the file came from.</summary>
    public const string DataKey = "s3";

    public static class Actions
    {
        /// <summary><c>{ workflowKey, connection, started }</c> per check that started runs: counts only.</summary>
        public const string FilesReceived = "S3FilesReceived";

        /// <summary><c>{ workflowKey, connection, reason }</c>: a file that started no run.</summary>
        public const string FileRejected = "S3FileRejected";

        /// <summary><c>{ workflowKey, connection, code }</c>: the first failed check of an outage.</summary>
        public const string PollFailed = "S3PollFailed";
    }

    internal const string Account = "s3";

    private static readonly CloudInputKind Kind =
        new(NodeCatalog.S3Folder, "s3", DataKey, "Amazon S3", Actions.FilesReceived, Actions.FileRejected, Actions.PollFailed, UnreadLast: true);

    private readonly IVersoDbContext _db = db;

    protected override DbSet<S3Watch> Watches => _db.S3Watches;
    protected override DbSet<S3Item> Items => _db.S3Items;

    protected override S3InputSettings Parse(JsonElement config) => S3InputSettings.Parse(config);

    protected override S3Watch NewWatch(Guid workflowId, string nodeId, string workflowKey, string connectionKey) => S3Watch.Start(workflowId, nodeId, workflowKey, connectionKey);

    protected override S3Item NewItem(Guid workflowId, string nodeId, string itemKey, string version, CloudFileState state, DateTimeOffset now) =>
        S3Item.Record(workflowId, nodeId, itemKey, version, state, now);

    protected override async Task<CloudFolder> OpenAsync(S3InputSettings settings, CancellationToken ct)
    {
        var connection = await _db.S3Connections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == settings.Connection, ct);
        var s3 = S3ConnectionChecks.Settings(connection, secrets, settings.Container);
        return new CloudFolder(
            Account, // a bucket's name is unique in all of AWS, so it is enough to tell files apart
            async (max, token) => await client.ListAsync(s3, settings.Container, settings.Folder, settings.Subfolders, max, token),
            (file, max, token) => client.ReadAsync(s3, settings.Container, (S3File)file, max, token));
    }

    protected override string? Unsupported(CloudFile file) => S3Rules.IsAddressable(file.Name) ? null : "s3.name_unsupported";

    protected override bool ConcernsOneFile(string code) =>
        code is "s3.access_denied" or "s3.content_mismatch" or "s3.archived" or "s3.file_unreadable";

    protected override JsonObject Source(string account, S3InputSettings settings, CloudFile file) => new()
    {
        ["bucket"] = settings.Container,
        ["folder"] = file.Folder,
        ["name"] = file.FileName,
        ["modifiedAt"] = FetchFileStep.Time(file.Modified),
    };

    protected override Upload Stage(Guid workflowId, string fileName, UploadType type, byte[] content, string sha256, string actorId, DateTimeOffset now, string nodeId) =>
        Upload.StageS3(workflowId, fileName, type.Extension, type.ContentType, content, sha256, actorId, now, nodeId);

    protected override CloudStorageException Failure(string code) => new S3Exception(code);
}
