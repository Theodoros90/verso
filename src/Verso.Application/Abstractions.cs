using Microsoft.EntityFrameworkCore;
using Verso.Domain.Audit;
using Verso.Domain.Documents;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Domain.Templates;
using Verso.Domain.Workflows;

namespace Verso.Application;

/// <summary>Persistence as seen by use cases. Implemented by the EF Core context in Infrastructure.</summary>
public interface IVersoDbContext
{
    DbSet<Template> Templates { get; }
    DbSet<TemplateVersion> TemplateVersions { get; }
    DbSet<DocumentCategory> DocumentCategories { get; }
    DbSet<FormatSettings> FormatSettings { get; }
    DbSet<SharedImage> SharedImages { get; }
    DbSet<SharedImageRevision> SharedImageRevisions { get; }
    DbSet<Verso.Domain.Mail.EmailRelay> EmailRelays { get; }
    DbSet<Verso.Domain.Mail.EmailRelayTest> EmailRelayTests { get; }
    DbSet<Verso.Domain.Connections.DatabaseConnection> DatabaseConnections { get; }
    DbSet<Verso.Domain.Connections.DatabaseConnectionTest> DatabaseConnectionTests { get; }
    DbSet<Verso.Domain.Connections.ApiConnection> ApiConnections { get; }
    DbSet<Verso.Domain.Connections.ApiConnectionTest> ApiConnectionTests { get; }
    DbSet<Verso.Domain.Connections.SmsConnection> SmsConnections { get; }
    DbSet<Verso.Domain.Connections.SmsConnectionTest> SmsConnectionTests { get; }
    DbSet<Verso.Domain.Connections.MailboxConnection> MailboxConnections { get; }
    DbSet<Verso.Domain.Connections.MailboxConnectionTest> MailboxConnectionTests { get; }
    DbSet<Verso.Domain.Connections.SftpConnection> SftpConnections { get; }
    DbSet<Verso.Domain.Connections.SftpConnectionTest> SftpConnectionTests { get; }
    DbSet<Verso.Domain.Connections.FtpsConnection> FtpsConnections { get; }
    DbSet<Verso.Domain.Connections.FtpsConnectionTest> FtpsConnectionTests { get; }
    DbSet<Verso.Domain.Connections.SharePointConnection> SharePointConnections { get; }
    DbSet<Verso.Domain.Connections.SharePointConnectionTest> SharePointConnectionTests { get; }
    DbSet<Verso.Domain.Connections.AzureBlobConnection> AzureBlobConnections { get; }
    DbSet<Verso.Domain.Connections.AzureBlobConnectionTest> AzureBlobConnectionTests { get; }
    DbSet<Verso.Domain.Connections.S3Connection> S3Connections { get; }
    DbSet<Verso.Domain.Connections.S3ConnectionTest> S3ConnectionTests { get; }
    DbSet<Verso.Domain.Connections.PrinterConnection> PrinterConnections { get; }
    DbSet<Verso.Domain.Connections.PrinterConnectionTest> PrinterConnectionTests { get; }
    DbSet<Verso.Domain.Connections.SignatureConnection> SignatureConnections { get; }
    DbSet<Verso.Domain.Connections.SignatureConnectionTest> SignatureConnectionTests { get; }
    DbSet<Verso.Domain.Connections.Webhook> Webhooks { get; }
    DbSet<Verso.Domain.Connections.WebhookDelivery> WebhookDeliveries { get; }
    DbSet<AuditEntry> AuditEntries { get; }
    DbSet<PdfPreview> PdfPreviews { get; }
    DbSet<Workflow> Workflows { get; }
    DbSet<WorkflowVersion> WorkflowVersions { get; }
    DbSet<ScriptLibrary> ScriptLibraries { get; }
    DbSet<DatabaseCommand> DatabaseCommands { get; }
    DbSet<ExcelTemplate> ExcelTemplates { get; }
    DbSet<ExcelTemplateRevision> ExcelTemplateRevisions { get; }
    DbSet<Execution> Executions { get; }
    DbSet<ExecutionStep> ExecutionSteps { get; }
    DbSet<ExecutionEvent> ExecutionEvents { get; }
    DbSet<Document> Documents { get; }
    DbSet<ArchiveRecord> ArchiveRecords { get; }
    DbSet<FolderLocation> FolderLocations { get; }
    DbSet<TypedFolderPath> TypedFolderPaths { get; }
    DbSet<FolderWatch> FolderWatches { get; }
    DbSet<FolderFile> FolderFiles { get; }
    DbSet<FolderAccessTest> FolderAccessTests { get; }
    DbSet<Verso.Domain.Connections.AiConnection> AiConnections { get; }
    DbSet<Verso.Domain.Connections.AiConnectionTest> AiConnectionTests { get; }
    DbSet<Verso.Domain.Connections.MappingSuggestion> MappingSuggestions { get; }
    DbSet<Verso.Domain.Templates.TemplateTextRequest> TemplateTextRequests { get; }
    DbSet<Verso.Domain.Assistant.AssistantMessage> AssistantMessages { get; }
    DbSet<Upload> Uploads { get; }
    DbSet<MailAttachment> MailAttachments { get; }
    DbSet<MailboxWatch> MailboxWatches { get; }
    DbSet<SftpWatch> SftpWatches { get; }
    DbSet<FtpsWatch> FtpsWatches { get; }
    DbSet<SharePointWatch> SharePointWatches { get; }
    DbSet<SharePointItem> SharePointItems { get; }
    DbSet<AzureBlobWatch> AzureBlobWatches { get; }
    DbSet<AzureBlobItem> AzureBlobItems { get; }
    DbSet<S3Watch> S3Watches { get; }
    DbSet<S3Item> S3Items { get; }
    DbSet<DatabaseWatch> DatabaseWatches { get; }
    DbSet<ErpWatch> ErpWatches { get; }
    DbSet<ScheduleWatch> ScheduleWatches { get; }
    DbSet<DedupKey> DedupKeys { get; }
    DbSet<EventWait> EventWaits { get; }
    DbSet<SignatureRequest> SignatureRequests { get; }
    DbSet<PrintJobWait> PrintJobWaits { get; }
    DbSet<FormRequest> FormRequests { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Lets a use case discard tracked changes after a lost race (e.g. another Worker claimed the same file).</summary>
    Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker ChangeTracker { get; }

    /// <summary>Tells EF which rowversion the caller last saw, so a concurrent change fails the save.</summary>
    void SetOriginalRowVersion(TemplateVersion version, byte[] rowVersion);

    /// <inheritdoc cref="SetOriginalRowVersion(TemplateVersion, byte[])"/>
    void SetOriginalRowVersion(WorkflowVersion version, byte[] rowVersion);

    /// <summary>
    /// Deletes a deactivated workflow that never ran through the database procedure <c>workflows.DeleteNeverRunWorkflow</c> (ADR 0057), and records
    /// <paramref name="audit"/> in the same transaction when it was deleted. Returns the procedure's result: 0 deleted, 1 not found, 2 still active,
    /// 3 has runs, 4 has input records.
    /// </summary>
    Task<int> DeleteNeverRunWorkflowAsync(Guid workflowId, Verso.Domain.Audit.AuditEntry audit, CancellationToken ct);

    /// <summary>
    /// Deletes a template no workflow names and no run or document used, through the database procedure <c>templates.DeleteUnusedTemplate</c> (ADR 0058),
    /// and records <paramref name="audit"/> in the same transaction when it was deleted. Returns 0 deleted, 1 not found, 2 a workflow names it, 3 a run or document used it.
    /// </summary>
    Task<int> DeleteUnusedTemplateAsync(Guid templateId, Verso.Domain.Audit.AuditEntry audit, CancellationToken ct);
}

/// <summary>The person (or service) performing the current request; recorded on changes and audit entries.</summary>
public interface ICurrentUser
{
    string Id { get; }
    string Name { get; }

    /// <summary>Verso roles of the person (see <see cref="Roles"/>). Until Entra ID exists these come from configuration.</summary>
    IReadOnlyCollection<string> Roles { get; }
}

/// <summary>The Worker's own identity, recorded on runs it starts by itself (folder input).</summary>
public sealed class WorkerUser : ICurrentUser
{
    public string Id => Ingestion.FolderIngestion.ActorId;
    public string Name => Ingestion.FolderIngestion.ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>
/// Proposed roles (plan §7). M8 only enforces the payload restriction; the full endpoint × role matrix is M9.
/// </summary>
public static class Roles
{
    public const string Viewer = "Viewer";
    public const string Operator = "Operator";
    public const string TemplateAuthor = "TemplateAuthor";
    public const string WorkflowAuthor = "WorkflowAuthor";
    public const string Auditor = "Auditor";
    public const string Admin = "Admin";

    /// <summary>Submitted payloads may hold personal data: only auditors and admins read them (plan §7).</summary>
    public static bool CanReadPayloads(this ICurrentUser user) =>
        user.Roles.Contains(Auditor, StringComparer.OrdinalIgnoreCase) || user.Roles.Contains(Admin, StringComparer.OrdinalIgnoreCase);
}
