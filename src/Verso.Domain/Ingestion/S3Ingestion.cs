namespace Verso.Domain.Ingestion;

/// <summary>The poll state of one Amazon S3 input of a workflow (ADR 0099).</summary>
public sealed class S3Watch : CloudFolderWatch
{
    private S3Watch() { } // EF Core

    public static S3Watch Start(Guid workflowId, string nodeId, string workflowKey, string connectionKey) =>
        Begin(new S3Watch(), workflowId, nodeId, workflowKey, connectionKey);
}

/// <summary>One file an Amazon S3 input has dealt with (ADR 0099).</summary>
public sealed class S3Item : CloudFileItem
{
    private S3Item() { } // EF Core

    public static S3Item Record(Guid workflowId, string nodeId, string itemKey, string version, CloudFileState state, DateTimeOffset now) =>
        Fill(new S3Item(), workflowId, nodeId, itemKey, version, state, now);
}
