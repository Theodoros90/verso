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
    public DbSet<Verso.Domain.Connections.ApiConnection> ApiConnections => Set<Verso.Domain.Connections.ApiConnection>();
    public DbSet<Verso.Domain.Connections.ApiConnectionTest> ApiConnectionTests => Set<Verso.Domain.Connections.ApiConnectionTest>();
    public DbSet<Verso.Domain.Connections.SmsConnection> SmsConnections => Set<Verso.Domain.Connections.SmsConnection>();
    public DbSet<Verso.Domain.Connections.SmsConnectionTest> SmsConnectionTests => Set<Verso.Domain.Connections.SmsConnectionTest>();
    public DbSet<Verso.Domain.Connections.MailboxConnection> MailboxConnections => Set<Verso.Domain.Connections.MailboxConnection>();
    public DbSet<Verso.Domain.Connections.MailboxConnectionTest> MailboxConnectionTests => Set<Verso.Domain.Connections.MailboxConnectionTest>();
    public DbSet<Verso.Domain.Connections.SftpConnection> SftpConnections => Set<Verso.Domain.Connections.SftpConnection>();
    public DbSet<Verso.Domain.Connections.SftpConnectionTest> SftpConnectionTests => Set<Verso.Domain.Connections.SftpConnectionTest>();
    public DbSet<Verso.Domain.Connections.SignatureConnection> SignatureConnections => Set<Verso.Domain.Connections.SignatureConnection>();
    public DbSet<Verso.Domain.Connections.SignatureConnectionTest> SignatureConnectionTests => Set<Verso.Domain.Connections.SignatureConnectionTest>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<PdfPreview> PdfPreviews => Set<PdfPreview>();
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<WorkflowVersion> WorkflowVersions => Set<WorkflowVersion>();
    public DbSet<ScriptLibrary> ScriptLibraries => Set<ScriptLibrary>();
    public DbSet<DatabaseCommand> DatabaseCommands => Set<DatabaseCommand>();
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
    public DbSet<Verso.Domain.Connections.MappingSuggestion> MappingSuggestions => Set<Verso.Domain.Connections.MappingSuggestion>();
    public DbSet<Verso.Domain.Assistant.AssistantMessage> AssistantMessages => Set<Verso.Domain.Assistant.AssistantMessage>();
    public DbSet<Upload> Uploads => Set<Upload>();
    public DbSet<MailAttachment> MailAttachments => Set<MailAttachment>();
    public DbSet<MailboxWatch> MailboxWatches => Set<MailboxWatch>();
    public DbSet<SftpWatch> SftpWatches => Set<SftpWatch>();
    public DbSet<DatabaseWatch> DatabaseWatches => Set<DatabaseWatch>();
    public DbSet<ScheduleWatch> ScheduleWatches => Set<ScheduleWatch>();
    public DbSet<DedupKey> DedupKeys => Set<DedupKey>();
    public DbSet<EventWait> EventWaits => Set<EventWait>();
    public DbSet<SignatureRequest> SignatureRequests => Set<SignatureRequest>();

    public void SetOriginalRowVersion(TemplateVersion version, byte[] rowVersion) =>
        Entry(version).Property(v => v.RowVersion).OriginalValue = rowVersion;

    public void SetOriginalRowVersion(WorkflowVersion version, byte[] rowVersion) =>
        Entry(version).Property(v => v.RowVersion).OriginalValue = rowVersion;

    public async Task<int> DeleteNeverRunWorkflowAsync(Guid workflowId, AuditEntry audit, CancellationToken ct)
    {
        await using var transaction = await Database.BeginTransactionAsync(ct);
        var result = new Microsoft.Data.SqlClient.SqlParameter("@result", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        await Database.ExecuteSqlRawAsync(
            "EXEC [workflows].[DeleteNeverRunWorkflow] @WorkflowId = @workflowId, @Result = @result OUTPUT",
            [new Microsoft.Data.SqlClient.SqlParameter("@workflowId", workflowId), result], ct);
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
