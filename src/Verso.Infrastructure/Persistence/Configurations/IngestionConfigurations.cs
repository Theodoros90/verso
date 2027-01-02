using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Verso.Domain.Ingestion;

namespace Verso.Infrastructure.Persistence.Configurations;

internal sealed class FolderLocationConfiguration : IEntityTypeConfiguration<FolderLocation>
{
    public void Configure(EntityTypeBuilder<FolderLocation> builder)
    {
        builder.ToTable("FolderLocations", Schemas.Ingestion);
        builder.HasKey(l => l.Key);
        builder.Property(l => l.Key).HasMaxLength(64).IsUnicode(false);
        builder.Property(l => l.Name).HasMaxLength(200).IsRequired();
        builder.Property(l => l.Problem).HasMaxLength(FolderLocation.MaxProblemLength);
        builder.Property(l => l.ReportedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class FolderWatchConfiguration : IEntityTypeConfiguration<FolderWatch>
{
    public void Configure(EntityTypeBuilder<FolderWatch> builder)
    {
        // Workflow ids reference the workflows schema by value, no foreign key (plan §3).
        builder.ToTable("FolderWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(48).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64).IsRequired();
        builder.Property(w => w.LastStatus).HasConversion<string>().HasMaxLength(16);
        builder.Property(w => w.LastError).HasMaxLength(FolderWatch.MaxErrorLength);
        builder.Property(w => w.RowVersion).IsRowVersion();
    }
}

internal sealed class FolderFileConfiguration : IEntityTypeConfiguration<FolderFile>
{
    public void Configure(EntityTypeBuilder<FolderFile> builder)
    {
        builder.ToTable("FolderFiles", Schemas.Ingestion, t =>
        {
            t.HasCheckConstraint("CK_FolderFiles_Completed",
                "([Status] = 'Completed' AND [CompletedAt] IS NOT NULL) OR ([Status] <> 'Completed' AND [CompletedAt] IS NULL)");
            t.HasCheckConstraint("CK_FolderFiles_Submitted", "[Status] <> 'Submitted' OR [ExecutionId] IS NOT NULL");
        });
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).ValueGeneratedNever();
        builder.Property(f => f.WorkflowKey).HasMaxLength(48).IsRequired();
        builder.Property(f => f.NodeId).HasMaxLength(64).IsRequired();
        foreach (var location in new[] { nameof(FolderFile.SourceLocation), nameof(FolderFile.ProcessedLocation), nameof(FolderFile.FailedLocation) })
        {
            builder.Property(location).HasMaxLength(64).IsUnicode(false).IsRequired();
        }

        foreach (var subfolder in new[] { nameof(FolderFile.SourceSubfolder), nameof(FolderFile.ProcessedSubfolder), nameof(FolderFile.FailedSubfolder) })
        {
            builder.Property(subfolder).HasMaxLength(200).IsRequired();
        }

        builder.Property(f => f.RelativePath).HasMaxLength(400).IsRequired();
        builder.Property(f => f.FileName).HasMaxLength(255).IsRequired();
        builder.Property(f => f.DeliveredName).HasMaxLength(300);
        builder.Property(f => f.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(f => f.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(f => f.Outcome).HasConversion<string>().HasMaxLength(16);
        builder.Property(f => f.ErrorCode).HasMaxLength(64).IsUnicode(false);
        builder.Property(f => f.ErrorMessage).HasMaxLength(FolderFile.MaxErrorLength);
        builder.Property(f => f.DeliveryError).HasMaxLength(FolderFile.MaxErrorLength);
        builder.Property(f => f.ClaimedBy).HasMaxLength(200).IsRequired();
        builder.Property(f => f.RowVersion).IsRowVersion();

        // The claim: while a file is Claimed, no other Worker can claim the same source file (insert fails).
        builder.HasIndex(f => new { f.SourceLocation, f.SourceSubfolder, f.RelativePath })
            .IsUnique().HasFilter("[Status] = 'Claimed'").HasDatabaseName("UX_FolderFiles_Claim");

        // One file per run: two files with the same data can't both own the run their content maps to.
        builder.HasIndex(f => f.ExecutionId).IsUnique().HasFilter("[ExecutionId] IS NOT NULL").HasDatabaseName("UX_FolderFiles_Execution");

        builder.HasIndex(f => new { f.Status, f.ClaimedAt }).HasFilter("[Status] <> 'Completed'").HasDatabaseName("IX_FolderFiles_Unfinished");
        builder.HasIndex(f => new { f.WorkflowId, f.ClaimedAt }).HasDatabaseName("IX_FolderFiles_Workflow");
    }
}

internal sealed class FolderAccessTestConfiguration : IEntityTypeConfiguration<FolderAccessTest>
{
    public void Configure(EntityTypeBuilder<FolderAccessTest> builder)
    {
        builder.ToTable("FolderAccessTests", Schemas.Ingestion);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Targets).HasMaxLength(2000).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Identity).HasMaxLength(200);
        builder.Property(t => t.Machine).HasMaxLength(200);
        builder.Property(t => t.Error).HasMaxLength(FolderAccessTest.MaxErrorLength);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_FolderAccessTests_RequestedAt"); // 24 h cleanup
    }
}

internal sealed class UploadConfiguration : IEntityTypeConfiguration<Upload>
{
    public void Configure(EntityTypeBuilder<Upload> builder)
    {
        // Workflow and execution ids reference other schemas by value, no foreign key (plan §3).
        builder.ToTable("Uploads", Schemas.Ingestion);
        builder.HasKey(u => u.Id);
        builder.Property(u => u.Id).ValueGeneratedNever();
        builder.Property(u => u.StartNodeId).HasMaxLength(64).HasDefaultValue("").IsRequired();
        builder.Property(u => u.FileName).HasMaxLength(Upload.MaxFileNameLength).IsRequired();
        builder.Property(u => u.Extension).HasMaxLength(Upload.MaxExtensionLength).IsUnicode(false).IsRequired();
        builder.Property(u => u.ContentType).HasMaxLength(Upload.MaxContentTypeLength).IsUnicode(false).IsRequired();
        builder.Property(u => u.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(u => u.Content).HasColumnType("varbinary(max)");
        builder.Property(u => u.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(u => u.UploadedBy).HasMaxLength(200).IsRequired();
        builder.Property(u => u.Kind).HasConversion<string>().HasMaxLength(16).IsUnicode(false).HasDefaultValue(UploadKind.Run).HasSentinel((UploadKind)(-1)).IsRequired();

        // The same file starts one run per File upload step only (ADR 0095); form files (ADR 0070) may repeat.
        builder.HasIndex(u => new { u.WorkflowId, u.StartNodeId, u.Sha256 }).IsUnique().HasFilter("[Kind] = 'Run'").HasDatabaseName("UX_Uploads_WorkflowHash");
        builder.HasIndex(u => new { u.ExecutionId, u.Position }).HasFilter("[Kind] = 'FormFile'").HasDatabaseName("IX_Uploads_FormFiles");

        // ADR 0072: the same ZIP starts its files' runs once; two uploads of it at the same moment can't both stage them.
        builder.Property(u => u.ZipSha256).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.HasIndex(u => new { u.WorkflowId, u.StartNodeId, u.ZipSha256, u.ZipNumber }).IsUnique().HasFilter("[Kind] = 'ZipEntry'").HasDatabaseName("UX_Uploads_ZipEntries");
        builder.HasIndex(u => new { u.Status, u.CreatedAt }).HasDatabaseName("IX_Uploads_StatusCreated");
    }
}

internal sealed class TypedFolderPathConfiguration: IEntityTypeConfiguration<TypedFolderPath>
{
    public void Configure(EntityTypeBuilder<TypedFolderPath> builder)
    {
        builder.ToTable("TypedFolderPaths", Schemas.Ingestion);
        builder.HasKey(p => p.Key);
        builder.Property(p => p.Key).HasMaxLength(64).IsUnicode(false);
        builder.Property(p => p.Path).HasMaxLength(Verso.Application.Ingestion.FolderPaths.MaxPathLength).IsRequired();
        builder.Property(p => p.FirstRegisteredBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class MailAttachmentConfiguration : IEntityTypeConfiguration<MailAttachment>
{
    public void Configure(EntityTypeBuilder<MailAttachment> builder)
    {
        // Workflow and execution ids reference other schemas by value, no foreign key (plan section 3). ADR 0024.
        builder.ToTable("MailAttachments", Schemas.Ingestion);
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.RunKey).HasMaxLength(MailAttachment.MaxRunKeyLength).IsUnicode(false).IsRequired();
        builder.Property(a => a.FileName).HasMaxLength(MailAttachment.MaxFileNameLength).IsRequired();
        builder.Property(a => a.Extension).HasMaxLength(16).IsUnicode(false).IsRequired();
        builder.Property(a => a.ContentType).HasMaxLength(100).IsUnicode(false).IsRequired();
        builder.Property(a => a.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(a => a.Content).HasColumnType("varbinary(max)");
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.HasIndex(a => new { a.WorkflowId, a.RunKey, a.Position }).IsUnique().HasDatabaseName("UX_MailAttachments_RunPosition");
        builder.HasIndex(a => new { a.Status, a.CreatedAt }).HasDatabaseName("IX_MailAttachments_StatusCreated");
    }
}

internal sealed class MailboxWatchConfiguration : IEntityTypeConfiguration<MailboxWatch>
{
    public void Configure(EntityTypeBuilder<MailboxWatch> builder)
    {
        builder.ToTable("MailboxWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class SftpWatchConfiguration : IEntityTypeConfiguration<SftpWatch>
{
    public void Configure(EntityTypeBuilder<SftpWatch> builder)
    {
        // ADR 0044. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("SftpWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class DatabaseWatchConfiguration : IEntityTypeConfiguration<DatabaseWatch>
{
    public void Configure(EntityTypeBuilder<DatabaseWatch> builder)
    {
        // ADR 0025. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("DatabaseWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.Schedule).HasMaxLength(DatabaseWatch.MaxScheduleLength).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class ErpWatchConfiguration : IEntityTypeConfiguration<ErpWatch>
{
    public void Configure(EntityTypeBuilder<ErpWatch> builder)
    {
        // ADR 0096. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("ErpWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.Schedule).HasMaxLength(ErpWatch.MaxScheduleLength).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class ScheduleWatchConfiguration : IEntityTypeConfiguration<ScheduleWatch>
{
    public void Configure(EntityTypeBuilder<ScheduleWatch> builder)
    {
        // ADR 0026. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("ScheduleWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.Schedule).HasMaxLength(ScheduleWatch.MaxScheduleLength).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class DedupKeyConfiguration : IEntityTypeConfiguration<DedupKey>
{
    public void Configure(EntityTypeBuilder<DedupKey> builder)
    {
        // ADR 0033. Workflow and run ids reference other schemas by value, no foreign key (plan section 3). In ingestion, not executions: the
        // Worker deletes released and expired keys, and the executions schema denies DELETE.
        builder.ToTable("DedupKeys", Schemas.Ingestion);
        builder.HasKey(k => k.Id);
        builder.Property(k => k.Id).ValueGeneratedNever();
        builder.Property(k => k.KeyPath).HasMaxLength(DedupKey.MaxKeyPathLength).IsRequired();
        builder.Property(k => k.KeyHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(k => k.NodeId).HasMaxLength(DedupKey.MaxNodeIdLength).IsRequired();

        // The claim: one row per key, per batch run (null = across runs). No filter: SQL Server treats NULLs as equal in an unfiltered unique
        // index, so across-runs keys are unique too (EF would otherwise filter out the nulls).
        builder.HasIndex(k => new { k.WorkflowId, k.KeyPath, k.KeyHash, k.BatchExecutionId }).IsUnique().HasFilter(null).HasDatabaseName("UX_DedupKeys_Key");
        builder.HasIndex(k => k.ExecutionId).HasDatabaseName("IX_DedupKeys_Execution");
        builder.HasIndex(k => k.ExpiresAt).HasDatabaseName("IX_DedupKeys_Expires");
    }
}

internal sealed class EventWaitConfiguration : IEntityTypeConfiguration<EventWait>
{
    public void Configure(EntityTypeBuilder<EventWait> builder)
    {
        // ADR 0036. Workflow and run ids reference other schemas by value, no foreign key (plan section 3). In ingestion, not executions: the
        // Worker removes resolved rows, and the executions schema denies DELETE.
        builder.ToTable("EventWaits", Schemas.Ingestion);
        builder.HasKey(w => w.Id);
        builder.Property(w => w.Id).ValueGeneratedNever();
        builder.Property(w => w.NodeId).HasMaxLength(EventWait.MaxNodeIdLength).IsRequired();
        // Event names match exactly, as keys do (by fingerprint): case-sensitive, stated explicitly rather than left to the database default.
        builder.Property(w => w.EventName).HasMaxLength(EventWait.MaxEventLength).IsRequired().UseCollation("Latin1_General_100_CS_AS");
        builder.Property(w => w.KeyHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();

        // One wait per run, step and loop item (a redelivered job finds it); an arriving event looks up the unresolved waits by name and key.
        builder.HasIndex(w => new { w.ExecutionId, w.NodeId, w.Iteration }).IsUnique().HasDatabaseName("UX_EventWaits_Step");
        builder.HasIndex(w => new { w.EventName, w.KeyHash }).HasFilter("[ResolvedAt] IS NULL").HasDatabaseName("IX_EventWaits_Event");
        builder.HasIndex(w => w.DueAt).HasFilter("[ResolvedAt] IS NULL").HasDatabaseName("IX_EventWaits_Due");
        builder.HasIndex(w => w.ResolvedAt).HasDatabaseName("IX_EventWaits_Resolved");
    }
}

internal sealed class SignatureRequestConfiguration : IEntityTypeConfiguration<SignatureRequest>
{
    public void Configure(EntityTypeBuilder<SignatureRequest> builder)
    {
        // ADR 0042. As EventWaits: in ingestion (the Worker removes resolved rows), run ids by value, no foreign key. No signer, subject or message.
        builder.ToTable("SignatureRequests", Schemas.Ingestion);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.NodeId).HasMaxLength(SignatureRequest.MaxNodeIdLength).IsRequired();
        builder.Property(r => r.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(r => r.EnvelopeId).HasMaxLength(SignatureRequest.MaxEnvelopeIdLength).IsUnicode(false).IsRequired();
        builder.Property(r => r.LastError).HasMaxLength(SignatureRequest.MaxCodeLength);

        // One request per run, step and loop item; the Worker looks up the open ones by their next check.
        builder.HasIndex(r => new { r.ExecutionId, r.NodeId, r.Iteration }).IsUnique().HasDatabaseName("UX_SignatureRequests_Step");
        builder.HasIndex(r => r.NextCheckAt).HasFilter("[ResolvedAt] IS NULL").HasDatabaseName("IX_SignatureRequests_NextCheck");
        builder.HasIndex(r => r.ResolvedAt).HasDatabaseName("IX_SignatureRequests_Resolved");
    }
}

internal sealed class PrintJobWaitConfiguration : IEntityTypeConfiguration<PrintJobWait>
{
    public void Configure(EntityTypeBuilder<PrintJobWait> builder)
    {
        // ADR 0084. As SignatureRequests: in ingestion (the Worker removes resolved rows), run ids by value, no foreign key.
        builder.ToTable("PrintJobs", Schemas.Ingestion);
        builder.HasKey(w => w.Id);
        builder.Property(w => w.Id).ValueGeneratedNever();
        builder.Property(w => w.NodeId).HasMaxLength(PrintJobWait.MaxNodeIdLength).IsRequired();
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.LastError).HasMaxLength(PrintJobWait.MaxCodeLength);

        // One OPEN job per run, step and loop item: an operator retry after a cancelled job sends another.
        builder.HasIndex(w => new { w.ExecutionId, w.NodeId, w.Iteration }).IsUnique().HasFilter("[ResolvedAt] IS NULL").HasDatabaseName("UX_PrintJobs_OpenStep");
        builder.HasIndex(w => w.NextCheckAt).HasFilter("[ResolvedAt] IS NULL").HasDatabaseName("IX_PrintJobs_NextCheck");
        builder.HasIndex(w => w.ResolvedAt).HasDatabaseName("IX_PrintJobs_Resolved");
    }
}

internal sealed class FtpsWatchConfiguration : IEntityTypeConfiguration<FtpsWatch>
{
    public void Configure(EntityTypeBuilder<FtpsWatch> builder)
    {
        // ADR 0064. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("FtpsWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class SharePointWatchConfiguration : IEntityTypeConfiguration<SharePointWatch>
{
    public void Configure(EntityTypeBuilder<SharePointWatch> builder)
    {
        // ADR 0097. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("SharePointWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.SourceKey).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(w => w.Schedule).HasMaxLength(SharePointWatch.MaxScheduleLength);
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class SharePointItemConfiguration : IEntityTypeConfiguration<SharePointItem>
{
    public void Configure(EntityTypeBuilder<SharePointItem> builder)
    {
        // ADR 0097. The key makes a second run of one file impossible: the row is saved with the run. The version is a concurrency token, so two Workers
        // can't both start a run for the same change.
        builder.ToTable("SharePointItems", Schemas.Ingestion);
        builder.HasKey(i => new { i.WorkflowId, i.NodeId, i.ItemKey });
        builder.Property(i => i.WorkflowId).ValueGeneratedNever();
        builder.Property(i => i.NodeId).HasMaxLength(64);
        builder.Property(i => i.ItemKey).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(i => i.Version).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsConcurrencyToken().IsRequired();
        builder.Property(i => i.State).HasConversion<string>().HasMaxLength(16).IsUnicode(false).IsRequired();
    }
}

internal sealed class AzureBlobWatchConfiguration : IEntityTypeConfiguration<AzureBlobWatch>
{
    public void Configure(EntityTypeBuilder<AzureBlobWatch> builder)
    {
        // ADR 0098. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("AzureBlobWatches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.SourceKey).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class AzureBlobItemConfiguration : IEntityTypeConfiguration<AzureBlobItem>
{
    public void Configure(EntityTypeBuilder<AzureBlobItem> builder)
    {
        // ADR 0098. The key makes a second run of one file impossible: the row is saved with the run. The version is a concurrency token, so two Workers
        // can't both start a run for the same change.
        builder.ToTable("AzureBlobItems", Schemas.Ingestion);
        builder.HasKey(i => new { i.WorkflowId, i.NodeId, i.ItemKey });
        builder.Property(i => i.WorkflowId).ValueGeneratedNever();
        builder.Property(i => i.NodeId).HasMaxLength(64);
        builder.Property(i => i.ItemKey).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(i => i.Version).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsConcurrencyToken().IsRequired();
        builder.Property(i => i.State).HasConversion<string>().HasMaxLength(16).IsUnicode(false).IsRequired();
    }
}

internal sealed class S3WatchConfiguration : IEntityTypeConfiguration<S3Watch>
{
    public void Configure(EntityTypeBuilder<S3Watch> builder)
    {
        // ADR 0099. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("S3Watches", Schemas.Ingestion);
        builder.HasKey(w => new { w.WorkflowId, w.NodeId }); // one row per input step (ADR 0095)
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.NodeId).HasMaxLength(64);
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.SourceKey).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class S3ItemConfiguration : IEntityTypeConfiguration<S3Item>
{
    public void Configure(EntityTypeBuilder<S3Item> builder)
    {
        // ADR 0099. The key makes a second run of one file impossible: the row is saved with the run. The version is a concurrency token, so two Workers
        // can't both start a run for the same change.
        builder.ToTable("S3Items", Schemas.Ingestion);
        builder.HasKey(i => new { i.WorkflowId, i.NodeId, i.ItemKey });
        builder.Property(i => i.WorkflowId).ValueGeneratedNever();
        builder.Property(i => i.NodeId).HasMaxLength(64);
        builder.Property(i => i.ItemKey).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(i => i.Version).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsConcurrencyToken().IsRequired();
        builder.Property(i => i.State).HasConversion<string>().HasMaxLength(16).IsUnicode(false).IsRequired();
    }
}

internal sealed class FormRequestConfiguration : IEntityTypeConfiguration<FormRequest>
{
    public void Configure(EntityTypeBuilder<FormRequest> builder)
    {
        // ADR 0071. Workflow and run ids reference other schemas by value, no foreign key (plan section 3).
        builder.ToTable("FormRequests", Schemas.Ingestion);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.WorkflowKey).HasMaxLength(FormRequest.MaxWorkflowKeyLength).IsRequired();
        builder.Property(r => r.TokenHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(r => r.Carried).HasMaxLength(FormRequest.MaxCarriedLength).IsRequired();
        builder.Property(r => r.SourceNodeId).HasMaxLength(FormRequest.MaxNodeIdLength).IsRequired();
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false).IsRequired();
        builder.Property(r => r.RowVersion).IsRowVersion();

        // The page finds a link by its token's hash; one link per run, step and loop item (a resumed run finds it); the daily cap counts used links.
        builder.HasIndex(r => r.TokenHash).IsUnique().HasDatabaseName("UX_FormRequests_TokenHash");
        builder.HasIndex(r => new { r.SourceExecutionId, r.SourceNodeId, r.SourceIteration }).IsUnique().HasDatabaseName("UX_FormRequests_Source");
        builder.HasIndex(r => new { r.WorkflowId, r.UsedAt }).HasFilter("[UsedAt] IS NOT NULL").HasDatabaseName("IX_FormRequests_Used");
        builder.HasIndex(r => r.ExpiresAt).HasFilter("[Status] = 'Open'").HasDatabaseName("IX_FormRequests_Open");
    }
}
