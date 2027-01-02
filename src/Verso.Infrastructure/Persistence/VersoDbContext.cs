using Microsoft.EntityFrameworkCore;
using Verso.Application;
using Verso.Domain.Audit;
using Verso.Domain.Documents;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Domain.Templates;
using Verso.Domain.Workflows;

namespace Verso.Infrastructure.Persistence;

/// <summary>
/// The single EF Core context for Verso. Each module keeps its tables in its own SQL schema
/// (see <see cref="Schemas"/>); mappings live in Persistence/Configurations.
/// </summary>
public sealed class VersoDbContext(DbContextOptions<VersoDbContext> options) : DbContext(options), IVersoDbContext
{
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<TemplateVersion> TemplateVersions => Set<TemplateVersion>();
    public DbSet<DocumentCategory> DocumentCategories => Set<DocumentCategory>();
    public DbSet<FormatSettings> FormatSettings => Set<FormatSettings>();
    public DbSet<SharedImage> SharedImages => Set<SharedImage>();
    public DbSet<SharedImageRevision> SharedImageRevisions => Set<SharedImageRevision>();
    public DbSet<Verso.Domain.Mail.EmailRelay> EmailRelays => Set<Verso.Domain.Mail.EmailRelay>();
    public DbSet<Verso.Domain.Mail.EmailRelayTest> EmailRelayTests => Set<Verso.Domain.Mail.EmailRelayTest>();
    public DbSet<Verso.Domain.Connections.DatabaseConnection> DatabaseConnections => Set<Verso.Domain.Connections.DatabaseConnection>();
    public DbSet<Verso.Domain.Connections.DatabaseConnectionTest> DatabaseConnectionTests => Set<Verso.Domain.Connections.DatabaseConnectionTest>();
    public DbSet<Verso.Domain.Connections.Webhook> Webhooks => Set<Verso.Domain.Connections.Webhook>();
    public DbSet<Verso.Domain.Connections.WebhookDelivery> WebhookDeliveries => Set<Verso.Domain.Connections.WebhookDelivery>();
    public DbSet<Verso.Domain.Connections.ApiConnection> ApiConnections => Set<Verso.Domain.Connections.ApiConnection>();
    public DbSet<Verso.Domain.Connections.ApiConnectionTest> ApiConnectionTests => Set<Verso.Domain.Connections.ApiConnectionTest>();
    public DbSet<Verso.Domain.Connections.SmsConnection> SmsConnections => Set<Verso.Domain.Connections.SmsConnection>();
    public DbSet<Verso.Domain.Connections.SmsConnectionTest> SmsConnectionTests => Set<Verso.Domain.Connections.SmsConnectionTest>();
    public DbSet<Verso.Domain.Connections.MailboxConnection> MailboxConnections => Set<Verso.Domain.Connections.MailboxConnection>();
    public DbSet<Verso.Domain.Connections.MailboxConnectionTest> MailboxConnectionTests => Set<Verso.Domain.Connections.MailboxConnectionTest>();
    public DbSet<Verso.Domain.Connections.SftpConnection> SftpConnections => Set<Verso.Domain.Connections.SftpConnection>();
    public DbSet<Verso.Domain.Connections.SftpConnectionTest> SftpConnectionTests => Set<Verso.Domain.Connections.SftpConnectionTest>();
    public DbSet<Verso.Domain.Connections.FtpsConnection> FtpsConnections => Set<Verso.Domain.Connections.FtpsConnection>();
    public DbSet<Verso.Domain.Connections.FtpsConnectionTest> FtpsConnectionTests => Set<Verso.Domain.Connections.FtpsConnectionTest>();
    public DbSet<Verso.Domain.Connections.SharePointConnection> SharePointConnections => Set<Verso.Domain.Connections.SharePointConnection>();
    public DbSet<Verso.Domain.Connections.SharePointConnectionTest> SharePointConnectionTests => Set<Verso.Domain.Connections.SharePointConnectionTest>();
    public DbSet<Verso.Domain.Connections.AzureBlobConnection> AzureBlobConnections => Set<Verso.Domain.Connections.AzureBlobConnection>();
    public DbSet<Verso.Domain.Connections.AzureBlobConnectionTest> AzureBlobConnectionTests => Set<Verso.Domain.Connections.AzureBlobConnectionTest>();
    public DbSet<Verso.Domain.Connections.S3Connection> S3Connections => Set<Verso.Domain.Connections.S3Connection>();
    public DbSet<Verso.Domain.Connections.S3ConnectionTest> S3ConnectionTests => Set<Verso.Domain.Connections.S3ConnectionTest>();
    public DbSet<Verso.Domain.Connections.PrinterConnection> PrinterConnections => Set<Verso.Domain.Connections.PrinterConnection>();
    public DbSet<Verso.Domain.Connections.PrinterConnectionTest> PrinterConnectionTests => Set<Verso.Domain.Connections.PrinterConnectionTest>();
    public DbSet<Verso.Domain.Connections.SignatureConnection> SignatureConnections => Set<Verso.Domain.Connections.SignatureConnection>();
    public DbSet<Verso.Domain.Connections.SignatureConnectionTest> SignatureConnectionTests => Set<Verso.Domain.Connections.SignatureConnectionTest>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<PdfPreview> PdfPreviews => Set<PdfPreview>();
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<WorkflowVersion> WorkflowVersions => Set<WorkflowVersion>();
    public DbSet<ScriptLibrary> ScriptLibraries => Set<ScriptLibrary>();
    public DbSet<DatabaseCommand> DatabaseCommands => Set<DatabaseCommand>();
    public DbSet<ExcelTemplate> ExcelTemplates => Set<ExcelTemplate>();
    public DbSet<ExcelTemplateRevision> ExcelTemplateRevisions => Set<ExcelTemplateRevision>();
    public DbSet<Execution> Executions => Set<Execution>();
    public DbSet<ExecutionStep> ExecutionSteps => Set<ExecutionStep>();
    public DbSet<ExecutionEvent> ExecutionEvents => Set<ExecutionEvent>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<ArchiveRecord> ArchiveRecords => Set<ArchiveRecord>();
    public DbSet<FolderLocation> FolderLocations => Set<FolderLocation>();
    public DbSet<TypedFolderPath> TypedFolderPaths => Set<TypedFolderPath>();
    public DbSet<FolderWatch> FolderWatches => Set<FolderWatch>();
    public DbSet<FolderFile> FolderFiles => Set<FolderFile>();
    public DbSet<FolderAccessTest> FolderAccessTests => Set<FolderAccessTest>();
    public DbSet<Verso.Domain.Connections.AiConnection> AiConnections => Set<Verso.Domain.Connections.AiConnection>();
    public DbSet<Verso.Domain.Connections.AiConnectionTest> AiConnectionTests => Set<Verso.Domain.Connections.AiConnectionTest>();
    public DbSet<Verso.Domain.Connections.MappingSuggestion> MappingSuggestions => Set<Verso.Domain.Connections.MappingSuggestion>();
    public DbSet<Verso.Domain.Templates.TemplateTextRequest> TemplateTextRequests => Set<Verso.Domain.Templates.TemplateTextRequest>();
    public DbSet<Verso.Domain.Assistant.AssistantMessage> AssistantMessages => Set<Verso.Domain.Assistant.AssistantMessage>();
    public DbSet<Upload> Uploads => Set<Upload>();
    public DbSet<MailAttachment> MailAttachments => Set<MailAttachment>();
    public DbSet<MailboxWatch> MailboxWatches => Set<MailboxWatch>();
    public DbSet<SftpWatch> SftpWatches => Set<SftpWatch>();
    public DbSet<FtpsWatch> FtpsWatches => Set<FtpsWatch>();
    public DbSet<SharePointWatch> SharePointWatches => Set<SharePointWatch>();
    public DbSet<SharePointItem> SharePointItems => Set<SharePointItem>();
    public DbSet<AzureBlobWatch> AzureBlobWatches => Set<AzureBlobWatch>();
    public DbSet<AzureBlobItem> AzureBlobItems => Set<AzureBlobItem>();
    public DbSet<S3Watch> S3Watches => Set<S3Watch>();
    public DbSet<S3Item> S3Items => Set<S3Item>();
    public DbSet<DatabaseWatch> DatabaseWatches => Set<DatabaseWatch>();
    public DbSet<ErpWatch> ErpWatches => Set<ErpWatch>();
    public DbSet<ScheduleWatch> ScheduleWatches => Set<ScheduleWatch>();
    public DbSet<DedupKey> DedupKeys => Set<DedupKey>();
    public DbSet<EventWait> EventWaits => Set<EventWait>();
    public DbSet<SignatureRequest> SignatureRequests => Set<SignatureRequest>();
    public DbSet<PrintJobWait> PrintJobWaits => Set<PrintJobWait>();
    public DbSet<FormRequest> FormRequests => Set<FormRequest>();

    public void SetOriginalRowVersion(TemplateVersion version, byte[] rowVersion) =>
        Entry(version).Property(v => v.RowVersion).OriginalValue = rowVersion;

    public void SetOriginalRowVersion(WorkflowVersion version, byte[] rowVersion) =>
        Entry(version).Property(v => v.RowVersion).OriginalValue = rowVersion;

    public Task<int> DeleteNeverRunWorkflowAsync(Guid workflowId, AuditEntry audit, CancellationToken ct) =>
        DeleteThroughProcedureAsync("EXEC [workflows].[DeleteNeverRunWorkflow] @WorkflowId = @id, @Result = @result OUTPUT", workflowId, audit, ct);

    public Task<int> DeleteUnusedTemplateAsync(Guid templateId, AuditEntry audit, CancellationToken ct) =>
        DeleteThroughProcedureAsync("EXEC [templates].[DeleteUnusedTemplate] @TemplateId = @id, @Result = @result OUTPUT", templateId, audit, ct);

    /// <summary>Runs a delete procedure (ADR 0057, 0058; <paramref name="call"/> is one of the fixed texts above) and records <paramref name="audit"/> in the same transaction when it deleted (code 0).</summary>
    private async Task<int> DeleteThroughProcedureAsync(string call, Guid id, AuditEntry audit, CancellationToken ct)
    {
        await using var transaction = await Database.BeginTransactionAsync(ct);
        var result = new Microsoft.Data.SqlClient.SqlParameter("@result", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        await Database.ExecuteSqlRawAsync(call, [new Microsoft.Data.SqlClient.SqlParameter("@id", id), result], ct);
        var code = (int)result.Value;
        if (code == 0)
        {
            AuditEntries.Add(audit);
            await SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return code;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(VersoDbContext).Assembly);
    }
}
