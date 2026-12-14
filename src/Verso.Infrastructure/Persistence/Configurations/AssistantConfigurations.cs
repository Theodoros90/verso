using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Verso.Domain.Assistant;

namespace Verso.Infrastructure.Persistence.Configurations;

/// <summary>Assistant questions and answers (ADR 0045): only their author reads them, deleted after 24 hours.</summary>
internal sealed class AssistantMessageConfiguration : IEntityTypeConfiguration<AssistantMessage>
{
    public void Configure(EntityTypeBuilder<AssistantMessage> builder)
    {
        builder.ToTable("Messages", Schemas.Assistant);
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.Property(m => m.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(m => m.Model).HasMaxLength(100).IsRequired();
        builder.Property(m => m.Question).HasMaxLength(AssistantMessage.MaxQuestionLength).IsRequired();
        builder.Property(m => m.Context).IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(m => m.Code).HasMaxLength(64);
        builder.Property(m => m.Message).HasMaxLength(AssistantMessage.MaxMessageLength);
        builder.Property(m => m.AskedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(m => m.AskedAt).HasDatabaseName("IX_AssistantMessages_AskedAt"); // cleanup
        builder.HasIndex(m => new { m.AskedBy, m.Status }).HasDatabaseName("IX_AssistantMessages_AskedBy_Status"); // one question at a time per person
        builder.HasIndex(m => new { m.AskedBy, m.ConversationId }).HasDatabaseName("IX_AssistantMessages_AskedBy_ConversationId");
    }
}
