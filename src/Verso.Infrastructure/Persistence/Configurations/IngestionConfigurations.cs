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
        builder.HasKey(w => w.WorkflowId);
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
        builder.Property(u => u.FileName).HasMaxLength(Upload.MaxFileNameLength).IsRequired();
        builder.Property(u => u.Extension).HasMaxLength(Upload.MaxExtensionLength).IsUnicode(false).IsRequired();
        builder.Property(u => u.ContentType).HasMaxLength(Upload.MaxContentTypeLength).IsUnicode(false).IsRequired();
        builder.Property(u => u.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(u => u.Content).HasColumnType("varbinary(max)");
        builder.Property(u => u.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(u => u.UploadedBy).HasMaxLength(200).IsRequired();

        builder.HasIndex(u => new { u.WorkflowId, u.Sha256 }).IsUnique().HasDatabaseName("UX_Uploads_WorkflowHash");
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
        builder.HasKey(w => w.WorkflowId);
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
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
        builder.HasKey(w => w.WorkflowId);
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(w => w.Schedule).HasMaxLength(DatabaseWatch.MaxScheduleLength).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}

internal sealed class ScheduleWatchConfiguration : IEntityTypeConfiguration<ScheduleWatch>
{
    public void Configure(EntityTypeBuilder<ScheduleWatch> builder)
    {
        // ADR 0026. The workflow id references another schema by value, no foreign key (plan section 3).
        builder.ToTable("ScheduleWatches", Schemas.Ingestion);
        builder.HasKey(w => w.WorkflowId);
        builder.Property(w => w.WorkflowId).ValueGeneratedNever();
        builder.Property(w => w.WorkflowKey).HasMaxLength(100).IsRequired();
        builder.Property(w => w.Schedule).HasMaxLength(ScheduleWatch.MaxScheduleLength).IsRequired();
        builder.Property(w => w.LastCode).HasMaxLength(64);
    }
}
