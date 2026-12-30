using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Verso.Domain.Templates;

namespace Verso.Infrastructure.Persistence.Configurations;

internal sealed class TemplateConfiguration : IEntityTypeConfiguration<Template>
{
    public void Configure(EntityTypeBuilder<Template> builder)
    {
        builder.ToTable("Templates", Schemas.Templates);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Key).HasMaxLength(32).IsRequired();
        builder.HasIndex(t => t.Key).IsUnique();
        builder.Property(t => t.Name).HasMaxLength(200).IsRequired();
        builder.Property(t => t.Description).HasMaxLength(1000);
        builder.Property(t => t.DocumentType).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(t => t.Kind).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(t => t.FormatKey).HasMaxLength(48).IsUnicode(false);

        builder.HasMany(t => t.Versions)
            .WithOne()
            .HasForeignKey(v => v.TemplateId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(t => t.Versions).HasField("_versions").UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasOne<DocumentCategory>().WithMany().HasForeignKey(t => t.CategoryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(t => t.CategoryId);

        builder.Ignore(t => t.Draft);
        builder.Ignore(t => t.LatestPublished);
    }
}

internal sealed class TemplateVersionConfiguration : IEntityTypeConfiguration<TemplateVersion>
{
    public void Configure(EntityTypeBuilder<TemplateVersion> builder)
    {
        builder.ToTable("TemplateVersions", Schemas.Templates, t =>
        {
            // Published rows always carry a number and hash; drafts never do.
            t.HasCheckConstraint("CK_TemplateVersions_PublishedFields",
                "([Status] = 'Draft' AND [VersionNumber] IS NULL AND [ContentHash] IS NULL AND [PublishedAt] IS NULL) OR " +
                "([Status] = 'Published' AND [VersionNumber] IS NOT NULL AND [ContentHash] IS NOT NULL AND [PublishedAt] IS NOT NULL)");
        });
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Id).ValueGeneratedNever();
        builder.Property(v => v.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(v => v.ContentHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        builder.Property(v => v.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(v => v.UpdatedBy).HasMaxLength(200).IsRequired();
        builder.Property(v => v.PublishedBy).HasMaxLength(200);
        builder.Property(v => v.Formats).HasMaxLength(1000);
        builder.Property(v => v.Images).HasMaxLength(4000);
        builder.Property(v => v.RowVersion).IsRowVersion();

        builder.ComplexProperty(v => v.Content, content =>
        {
            content.Property(c => c.Layout).HasColumnName("Layout").IsRequired();
            content.Property(c => c.DataSchema).HasColumnName("DataSchema").IsRequired();
            content.Property(c => c.SampleData).HasColumnName("SampleData").IsRequired();
            content.ComplexProperty(c => c.PageSettings, page =>
            {
                page.Property(p => p.Size).HasColumnName("PageSize").HasMaxLength(16).IsRequired();
                page.Property(p => p.Orientation).HasColumnName("PageOrientation").HasMaxLength(16).IsRequired();
                page.Property(p => p.MarginTopMm).HasColumnName("MarginTopMm").HasPrecision(5, 2);
                page.Property(p => p.MarginRightMm).HasColumnName("MarginRightMm").HasPrecision(5, 2);
                page.Property(p => p.MarginBottomMm).HasColumnName("MarginBottomMm").HasPrecision(5, 2);
                page.Property(p => p.MarginLeftMm).HasColumnName("MarginLeftMm").HasPrecision(5, 2);
            });
        });

        // At most one draft per template, and version numbers unique per template: enforced by the database too.
        builder.HasIndex(v => v.TemplateId).IsUnique().HasFilter("[Status] = 'Draft'").HasDatabaseName("UX_TemplateVersions_OneDraft");
        builder.HasIndex(v => new { v.TemplateId, v.VersionNumber }).IsUnique().HasFilter("[VersionNumber] IS NOT NULL").HasDatabaseName("UX_TemplateVersions_Number");
    }
}

internal sealed class FormatSettingsConfiguration : IEntityTypeConfiguration<FormatSettings>
{
    public void Configure(EntityTypeBuilder<FormatSettings> builder)
    {
        builder.ToTable("FormatSettings", Schemas.Templates);
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        // The one row that existed before there could be several becomes the default set, key "default" (ADR 0053).
        builder.Property(s => s.Key).HasMaxLength(48).IsUnicode(false).IsRequired().HasDefaultValue(FormatSettings.DefaultKey);
        builder.HasIndex(s => s.Key).IsUnique().HasDatabaseName("UX_FormatSettings_Key");
        builder.Property(s => s.Name).HasMaxLength(100).IsRequired().HasDefaultValue("Default");
        builder.Property(s => s.IsDefault).HasDefaultValue(true);
        builder.HasIndex(s => s.IsDefault).IsUnique().HasFilter("[IsDefault] = 1").HasDatabaseName("UX_FormatSettings_Default");
        builder.Property(s => s.IsActive).HasDefaultValue(true);
        builder.Property(s => s.Value).HasMaxLength(1000).IsRequired();
        builder.Property(s => s.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class SharedImageConfiguration : IEntityTypeConfiguration<SharedImage>
{
    public void Configure(EntityTypeBuilder<SharedImage> builder)
    {
        builder.ToTable("SharedImages", Schemas.Templates);
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Id).ValueGeneratedNever();
        builder.Property(i => i.Key).HasMaxLength(48).IsUnicode(false).IsRequired();
        builder.HasIndex(i => i.Key).IsUnique().HasDatabaseName("UX_SharedImages_Key");
        builder.Property(i => i.Name).HasMaxLength(100).IsRequired();
        builder.Property(i => i.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(i => i.UpdatedBy).HasMaxLength(200).IsRequired();
        builder.Property(i => i.RowVersion).IsRowVersion();
    }
}

internal sealed class SharedImageRevisionConfiguration : IEntityTypeConfiguration<SharedImageRevision>
{
    public void Configure(EntityTypeBuilder<SharedImageRevision> builder)
    {
        builder.ToTable("SharedImageRevisions", Schemas.Templates, t =>
            t.HasCheckConstraint("CK_SharedImageRevisions_ContentType", $"[ContentType] IN ('{SharedImageRevision.Png}', '{SharedImageRevision.Jpeg}')"));
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.ContentType).HasMaxLength(16).IsUnicode(false).IsRequired();
        builder.Property(r => r.Content).IsRequired();
        builder.Property(r => r.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(r => r.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Ignore(r => r.DataUri);

        builder.HasOne<SharedImage>().WithMany().HasForeignKey(r => r.SharedImageId).OnDelete(DeleteBehavior.Restrict);
        // Two administrators replacing the picture at once can't both create revision n.
        builder.HasIndex(r => new { r.SharedImageId, r.Number }).IsUnique().HasDatabaseName("UX_SharedImageRevisions_Number");
    }
}

internal sealed class DocumentCategoryConfiguration : IEntityTypeConfiguration<DocumentCategory>
{
    public void Configure(EntityTypeBuilder<DocumentCategory> builder)
    {
        builder.ToTable("DocumentCategories", Schemas.Templates);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired().UseCollation("Latin1_General_100_CI_AS"); // names are unique case-insensitively, stated explicitly rather than left to the database default
        builder.HasIndex(c => c.Name).IsUnique().HasDatabaseName("UX_DocumentCategories_Name");
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
    }
}

/// <summary>Write with AI requests (ADR 0093); the Worker deletes them after 24 hours. No foreign key, so one never blocks deleting an unused template.</summary>
internal sealed class TemplateTextRequestConfiguration : IEntityTypeConfiguration<TemplateTextRequest>
{
    public void Configure(EntityTypeBuilder<TemplateTextRequest> builder)
    {
        builder.ToTable("TextRequests", Schemas.Templates);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(r => r.Model).HasMaxLength(100).IsRequired();
        builder.Property(r => r.Language).HasMaxLength(8).IsRequired();
        builder.Property(r => r.Tone).HasMaxLength(16).IsRequired();
        builder.Property(r => r.Length).HasMaxLength(16).IsRequired();
        builder.Property(r => r.Description).HasMaxLength(TemplateTextRequest.MaxDescriptionLength).IsRequired();
        builder.Property(r => r.Fields).IsRequired();
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(r => r.Code).HasMaxLength(64);
        builder.Property(r => r.Message).HasMaxLength(TemplateTextRequest.MaxMessageLength);
        builder.Property(r => r.RequestedBy).HasMaxLength(200).IsRequired();
        builder.Ignore(r => r.Order);
        builder.HasIndex(r => r.RequestedAt).HasDatabaseName("IX_TextRequests_RequestedAt"); // cleanup
        builder.HasIndex(r => new { r.RequestedBy, r.Status }).HasDatabaseName("IX_TextRequests_RequestedBy_Status"); // one request at a time per person
    }
}
