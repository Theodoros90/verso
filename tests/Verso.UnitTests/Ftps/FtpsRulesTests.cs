using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Verso.Application.Ftps;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Ftps;

/// <summary>ADR 0064: thumbprints, the certificate rule and the FTPS folder input's design-time checks. Self-signed synthetic certificates only.</summary>
public sealed class FtpsRulesTests
{
    private static X509Certificate2 SelfSigned(string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    [Theory]
    [InlineData("ab:cd:ef", "ABCDEF")]
    [InlineData(" 01 02-03\t", "010203")]
    [InlineData(null, "")]
    public void A_pasted_thumbprint_is_normalised(string? pasted, string expected) => Assert.Equal(expected, FtpsRules.NormaliseThumbprint(pasted));

    [Fact]
    public void Only_64_upper_case_hex_characters_are_a_thumbprint()
    {
        Assert.True(FtpsRules.IsValidThumbprint(new string('A', 64)));
        Assert.False(FtpsRules.IsValidThumbprint(new string('a', 64)));
        Assert.False(FtpsRules.IsValidThumbprint(new string('A', 40))); // a SHA-1 thumbprint is not accepted
    }

    [Fact]
    public void A_pinned_thumbprint_decides_alone_and_a_self_signed_certificate_passes_only_when_pinned()
    {
        using var certificate = SelfSigned("ftps.example.test");
        var thumbprint = FtpsCertificates.Thumbprint(certificate);

        Assert.Equal(64, thumbprint.Length);
        Assert.Null(FtpsCertificates.Check(certificate, "ftps.example.test", thumbprint.ToLowerInvariant(), (_, _) => false)); // pinned: system trust not asked
        Assert.Equal("ftps.certificate_mismatch", FtpsCertificates.Check(certificate, "ftps.example.test", new string('0', 64), (_, _) => true));
        Assert.Equal("ftps.certificate_untrusted", FtpsCertificates.Check(certificate, "ftps.example.test", "", FtpsCertificates.IsTrustedBySystem)); // self-signed, not pinned
        Assert.Null(FtpsCertificates.Check(certificate, "ftps.example.test", "", (_, _) => true));
    }

    [Fact]
    public void The_ftps_folder_step_is_an_input_that_needs_a_connection_and_distinct_folders()
    {
        var type = NodeCatalog.Find(NodeCatalog.FtpsFolder)!;
        Assert.Equal("input", type.Category);
        Assert.Contains("connection", type.ConfigSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));

        using var config = JsonDocument.Parse("""{ "connection": "partner", "folder": "/in", "poll": "hourly", "processedFolder": "/in", "failedFolder": "/in/failed" }""");
        var settings = Verso.Application.Sftp.SftpInputSettings.Parse(config.RootElement)!;
        Assert.Contains(settings.Problems(), p => p.Field == "processedFolder");
    }
}
