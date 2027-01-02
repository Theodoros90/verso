namespace Verso.Domain.Ingestion;

/// <summary>The poll state of one Azure Blob input of a workflow (ADR 0098).</summary>
public sealed class AzureBlobWatch : CloudFolderWatch
{
    private AzureBlobWatch() { } // EF Core

    public static AzureBlobWatch Start(Guid workflowId, string nodeId, string workflowKey, string connectionKey) =>
        Begin(new AzureBlobWatch(), workflowId, nodeId, workflowKey, connectionKey);
}

/// <summary>One file an Azure Blob input has dealt with (ADR 0098).</summary>
public sealed class AzureBlobItem : CloudFileItem
{
    private AzureBlobItem() { } // EF Core

    public static AzureBlobItem Record(Guid workflowId, string nodeId, string itemKey, string version, CloudFileState state, DateTimeOffset now) =>
        Fill(new AzureBlobItem(), workflowId, nodeId, itemKey, version, state, now);
}
