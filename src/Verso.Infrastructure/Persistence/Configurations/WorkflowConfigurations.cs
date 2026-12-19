using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Verso.Domain.Workflows;

namespace Verso.Infrastructure.Persistence.Configurations;

internal sealed class WorkflowConfiguration : IEntityTypeConfiguration<Workflow>
{
    public void Configure(EntityTypeBuilder<Workflow> builder)
    {
        builder.ToTable("Workflows", Schemas.Workflows);
        builder.HasKey(w => w.Id);
        builder.Property(w => w.Id).ValueGeneratedNever();
        builder.Property(w => w.Key).HasMaxLength(48).IsRequired();
        builder.HasIndex(w => w.Key).IsUnique();
        builder.Property(w => w.Name).HasMaxLength(200).IsRequired();
        builder.Property(w => w.Description).HasMaxLength(1000);
        builder.Property(w => w.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(w => w.IsActive).HasDefaultValue(true);
        builder.Property(w => w.FormatKey).HasMaxLength(48).IsUnicode(false);

        builder.HasMany(w => w.Versions).WithOne().HasForeignKey(v => v.WorkflowId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(w => w.Versions).HasField("_versions").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Ignore(w => w.Draft);
        builder.Ignore(w => w.LatestPublished);
    }
}

internal sealed class WorkflowVersionConfiguration : IEntityTypeConfiguration<WorkflowVersion>
{
    public void Configure(EntityTypeBuilder<WorkflowVersion> builder)
    {
        builder.ToTable("WorkflowVersions", Schemas.Workflows, t =>
        {
            t.HasCheckConstraint("CK_WorkflowVersions_PublishedFields",
                "([Status] = 'Draft' AND [VersionNumber] IS NULL AND [ContentHash] IS NULL AND [PublishedAt] IS NULL) OR " +
                "([Status] = 'Published' AND [VersionNumber] IS NOT NULL AND [ContentHash] IS NOT NULL AND [PublishedAt] IS NOT NULL)");
        });
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Id).ValueGeneratedNever();
        builder.Property(v => v.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(v => v.Definition).IsRequired();
        builder.Property(v => v.ContentHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(v => v.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(v => v.UpdatedBy).HasMaxLength(200).IsRequired();
        builder.Property(v => v.PublishedBy).HasMaxLength(200);
        builder.Property(v => v.Formats).HasMaxLength(1000);
        builder.Property(v => v.Commands); // nvarchar(max): the shared database commands frozen at publish (ADR 0052)
        builder.Property(v => v.Scripts); // nvarchar(max): the shared JavaScript functions frozen at publish (ADR 0051)
        builder.Property(v => v.RowVersion).IsRowVersion();

        builder.HasIndex(v => v.WorkflowId).IsUnique().HasFilter("[Status] = 'Draft'").HasDatabaseName("UX_WorkflowVersions_OneDraft");
        builder.HasIndex(v => new { v.WorkflowId, v.VersionNumber }).IsUnique().HasFilter("[VersionNumber] IS NOT NULL").HasDatabaseName("UX_WorkflowVersions_Number");
    }
}

internal sealed class DatabaseCommandConfiguration : IEntityTypeConfiguration<DatabaseCommand>
{
    public void Configure(EntityTypeBuilder<DatabaseCommand> builder)
    {
        builder.ToTable("DatabaseCommands", Schemas.Workflows, t => t.HasCheckConstraint("CK_DatabaseCommands_Kind", "[Kind] IN ('query', 'procedure')"));
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(48).IsUnicode(false).IsRequired();
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Description).HasMaxLength(500).IsRequired();
        builder.Property(c => c.Connection).HasMaxLength(64).IsRequired();
        builder.Property(c => c.Kind).HasMaxLength(16).IsUnicode(false).IsRequired();
        builder.Property(c => c.Text).HasMaxLength(4000).IsRequired(); // SqlGuard.MaxLength
        builder.Property(c => c.Parameters).HasMaxLength(1500).IsUnicode(false).IsRequired(); // 20 names of up to 64 characters
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.RowVersion).IsRowVersion();
        builder.Ignore(c => c.Content);
        builder.HasIndex(c => c.Key).IsUnique();
    }
}

internal sealed class ScriptLibraryConfiguration : IEntityTypeConfiguration<ScriptLibrary>
{
    public void Configure(EntityTypeBuilder<ScriptLibrary> builder)
    {
        builder.ToTable("ScriptLibrary", Schemas.Workflows, t => t.HasCheckConstraint("CK_ScriptLibrary_Singleton", $"[Id] = {ScriptLibrary.SingletonId}"));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Script).IsRequired(); // nvarchar(max); ADR 0051 text, kept but no longer read (ADR 0054)
        builder.Property(s => s.Files).IsRequired().HasDefaultValue("[]"); // nvarchar(max) JSON; the service caps the files at ScriptLimits
        builder.Property(s => s.UpdatedBy).HasMaxLength(200).IsRequired();
        builder.Property(s => s.RowVersion).IsRowVersion();
    }
}
