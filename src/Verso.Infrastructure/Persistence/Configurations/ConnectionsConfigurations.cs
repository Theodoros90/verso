using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Verso.Domain.Connections;

namespace Verso.Infrastructure.Persistence.Configurations;

internal sealed class DatabaseConnectionConfiguration : IEntityTypeConfiguration<DatabaseConnection>
{
    public void Configure(EntityTypeBuilder<DatabaseConnection> builder)
    {
        builder.ToTable("DatabaseConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_DatabaseConnections_Key");
        builder.Property(c => c.Provider).HasMaxLength(16).IsRequired().HasDefaultValue("SqlServer");
        builder.Property(c => c.Port).HasDefaultValue(0);
        builder.Property(c => c.AllowWrites).HasDefaultValue(false);
        builder.Property(c => c.AllowProcedures).HasDefaultValue(false);
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Server).HasMaxLength(255).IsRequired();
        builder.Property(c => c.Database).HasMaxLength(128).IsRequired();
        builder.Property(c => c.UserName).HasMaxLength(128).IsRequired();
        builder.Property(c => c.PasswordProtected).HasMaxLength(1000); // AES-GCM text, never the password
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class DatabaseConnectionTestConfiguration : IEntityTypeConfiguration<DatabaseConnectionTest>
{
    public void Configure(EntityTypeBuilder<DatabaseConnectionTest> builder)
    {
        builder.ToTable("DatabaseConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(DatabaseConnectionTest.MaxMessageLength);
        builder.Property(t => t.ServerVersion).HasMaxLength(100);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_DatabaseConnectionTests_RequestedAt"); // cleanup
    }
}

internal sealed class ApiConnectionConfiguration : IEntityTypeConfiguration<ApiConnection>
{
    public void Configure(EntityTypeBuilder<ApiConnection> builder)
    {
        builder.ToTable("ApiConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_ApiConnections_Key");
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.BaseUrl).HasMaxLength(500).IsRequired();
        builder.Property(c => c.TestPath).HasMaxLength(500).IsRequired();
        builder.Property(c => c.AuthType).HasMaxLength(32).IsRequired();
        builder.Property(c => c.AuthName).HasMaxLength(200).IsRequired();
        builder.Property(c => c.TokenUrl).HasMaxLength(500).IsRequired();
        builder.Property(c => c.Scope).HasMaxLength(500).IsRequired();
        builder.Property(c => c.SecretProtected).HasMaxLength(4000); // AES-GCM text, never the secret
        builder.Property(c => c.AllowSending).HasDefaultValue(false); // ADR 0041
        builder.Property(c => c.AllowModifying).HasDefaultValue(false); // ADR 0081
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class ApiConnectionTestConfiguration : IEntityTypeConfiguration<ApiConnectionTest>
{
    public void Configure(EntityTypeBuilder<ApiConnectionTest> builder)
    {
        builder.ToTable("ApiConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(ApiConnectionTest.MaxMessageLength);
        builder.Property(t => t.ContentType).HasMaxLength(100);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_ApiConnectionTests_RequestedAt"); // cleanup
    }
}

internal sealed class SmsConnectionConfiguration : IEntityTypeConfiguration<SmsConnection>
{
    public void Configure(EntityTypeBuilder<SmsConnection> builder)
    {
        builder.ToTable("SmsConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_SmsConnections_Key");
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Provider).HasMaxLength(32).IsRequired();
        builder.Property(c => c.BaseUrl).HasMaxLength(500).IsRequired();
        builder.Property(c => c.Sender).HasMaxLength(32).IsRequired();
        builder.Property(c => c.MessageType).HasMaxLength(16).IsRequired();
        builder.Property(c => c.OrganisationPrefix).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Description).HasMaxLength(500).IsRequired();
        builder.Property(c => c.AllowSending).HasDefaultValue(false);
        builder.Property(c => c.AllowedCountryPrefixes).HasMaxLength(200).IsRequired().HasDefaultValue("");
        builder.Property(c => c.SecretProtected).HasMaxLength(4000); // AES-GCM text, never the API key
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class SmsConnectionTestConfiguration : IEntityTypeConfiguration<SmsConnectionTest>
{
    public void Configure(EntityTypeBuilder<SmsConnectionTest> builder)
    {
        builder.ToTable("SmsConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.RecipientProtected).HasMaxLength(1000); // AES-GCM text of the test number, removed once the test has run
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(SmsConnectionTest.MaxMessageLength);
        builder.Property(t => t.MessageId).HasMaxLength(100);
        builder.Property(t => t.RemainingCredits).HasPrecision(18, 4);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_SmsConnectionTests_RequestedAt"); // cleanup and rate limit
    }
}

internal sealed class MailboxConnectionConfiguration : IEntityTypeConfiguration<MailboxConnection>
{
    public void Configure(EntityTypeBuilder<MailboxConnection> builder)
    {
        builder.ToTable("MailboxConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_MailboxConnections_Key");
        builder.Property(c => c.Provider).HasMaxLength(16).IsRequired();
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Address).HasMaxLength(254).IsRequired();
        builder.Property(c => c.Server).HasMaxLength(255).IsRequired();
        builder.Property(c => c.Security).HasMaxLength(16).IsRequired();
        builder.Property(c => c.UserName).HasMaxLength(254).IsRequired();
        builder.Property(c => c.TenantId).HasMaxLength(64).IsRequired();
        builder.Property(c => c.ClientId).HasMaxLength(64).IsRequired();
        builder.Property(c => c.AllowReading).HasDefaultValue(false);
        builder.Property(c => c.SecretProtected).HasMaxLength(8000); // AES-GCM text, never the secret (a service-account key is about 3 KB)
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class MailboxConnectionTestConfiguration : IEntityTypeConfiguration<MailboxConnectionTest>
{
    public void Configure(EntityTypeBuilder<MailboxConnectionTest> builder)
    {
        builder.ToTable("MailboxConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(MailboxConnectionTest.MaxMessageLength);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_MailboxConnectionTests_RequestedAt"); // cleanup
    }
}

/// <summary>SFTP connections (ADR 0040): the password or private key and its passphrase are stored encrypted only, the host key fingerprint in clear (it is public).</summary>
internal sealed class SftpConnectionConfiguration : IEntityTypeConfiguration<SftpConnection>
{
    public void Configure(EntityTypeBuilder<SftpConnection> builder)
    {
        builder.ToTable("SftpConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_SftpConnections_Key");
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Host).HasMaxLength(255).IsRequired();
        builder.Property(c => c.UserName).HasMaxLength(100).IsRequired();
        builder.Property(c => c.AuthMethod).HasMaxLength(16).IsRequired();
        builder.Property(c => c.HostKeyFingerprint).HasMaxLength(64).IsRequired();
        builder.Property(c => c.AllowUploads).HasDefaultValue(false);
        builder.Property(c => c.AllowReading).HasDefaultValue(false);
        builder.Property(c => c.SecretProtected).HasMaxLength(32000); // AES-GCM text of a private key of up to 16 KB, never the key
        builder.Property(c => c.PassphraseProtected).HasMaxLength(4000);
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class SftpConnectionTestConfiguration : IEntityTypeConfiguration<SftpConnectionTest>
{
    public void Configure(EntityTypeBuilder<SftpConnectionTest> builder)
    {
        builder.ToTable("SftpConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(SftpConnectionTest.MaxMessageLength);
        builder.Property(t => t.PresentedFingerprint).HasMaxLength(64);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_SftpConnectionTests_RequestedAt"); // cleanup
    }
}

/// <summary>E-signature connections (ADR 0042): DocuSign accounts; the private key only as AES-GCM text.</summary>
internal sealed class SignatureConnectionConfiguration : IEntityTypeConfiguration<SignatureConnection>
{
    public void Configure(EntityTypeBuilder<SignatureConnection> builder)
    {
        builder.ToTable("SignatureConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_SignatureConnections_Key");
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Environment).HasMaxLength(16).IsRequired();
        builder.Property(c => c.AllowSending).HasDefaultValue(false);
        builder.Property(c => c.PrivateKeyProtected).HasMaxLength(32000); // AES-GCM text of a key of up to 16 KB, never the key
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class SignatureConnectionTestConfiguration : IEntityTypeConfiguration<SignatureConnectionTest>
{
    public void Configure(EntityTypeBuilder<SignatureConnectionTest> builder)
    {
        builder.ToTable("SignatureConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(SignatureConnectionTest.MaxMessageLength);
        builder.Property(t => t.AccountName).HasMaxLength(SignatureConnectionTest.MaxAccountNameLength);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_SignatureConnectionTests_RequestedAt"); // cleanup
    }
}

/// <summary>Suggest mappings requests (ADR 0031): field names only, deleted after 24 hours.</summary>
internal sealed class MappingSuggestionConfiguration : IEntityTypeConfiguration<MappingSuggestion>
{
    public void Configure(EntityTypeBuilder<MappingSuggestion> builder)
    {
        builder.ToTable("MappingSuggestions", Schemas.Connections);
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(s => s.Model).HasMaxLength(100).IsRequired();
        builder.Property(s => s.SourceFields).IsRequired();
        builder.Property(s => s.TargetFields).IsRequired();
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(s => s.Code).HasMaxLength(64);
        builder.Property(s => s.Message).HasMaxLength(MappingSuggestion.MaxMessageLength);
        builder.Property(s => s.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(s => s.RequestedAt).HasDatabaseName("IX_MappingSuggestions_RequestedAt"); // cleanup
        builder.HasIndex(s => new { s.RequestedBy, s.Status }).HasDatabaseName("IX_MappingSuggestions_RequestedBy_Status"); // one request at a time per person
    }
}



/// <summary>FTPS connections (ADR 0064): the password only as AES-GCM text.</summary>
internal sealed class FtpsConnectionConfiguration : IEntityTypeConfiguration<FtpsConnection>
{
    public void Configure(EntityTypeBuilder<FtpsConnection> builder)
    {
        builder.ToTable("FtpsConnections", Schemas.Connections);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Key).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_CI_AS");
        builder.HasIndex(c => c.Key).IsUnique().HasDatabaseName("UX_FtpsConnections_Key");
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Host).HasMaxLength(255).IsRequired();
        builder.Property(c => c.UserName).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Encryption).HasMaxLength(16).IsRequired();
        builder.Property(c => c.CertificateThumbprint).HasMaxLength(64).IsRequired();
        builder.Property(c => c.AllowReading).HasDefaultValue(false);
        builder.Property(c => c.AllowUploads).HasDefaultValue(false); // ADR 0080
        builder.Property(c => c.PasswordProtected).HasMaxLength(4000);
        builder.Property(c => c.CreatedBy).HasMaxLength(200).IsRequired();
        builder.Property(c => c.UpdatedBy).HasMaxLength(200).IsRequired();
    }
}

internal sealed class FtpsConnectionTestConfiguration : IEntityTypeConfiguration<FtpsConnectionTest>
{
    public void Configure(EntityTypeBuilder<FtpsConnectionTest> builder)
    {
        builder.ToTable("FtpsConnectionTests", Schemas.Connections);
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.ConnectionKey).HasMaxLength(64).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(t => t.Code).HasMaxLength(64);
        builder.Property(t => t.Message).HasMaxLength(FtpsConnectionTest.MaxMessageLength);
        builder.Property(t => t.PresentedThumbprint).HasMaxLength(64);
        builder.Property(t => t.RequestedBy).HasMaxLength(200).IsRequired();
        builder.HasIndex(t => t.RequestedAt).HasDatabaseName("IX_FtpsConnectionTests_RequestedAt"); // cleanup
    }
}
