using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf;
using Verso.Application.Sealing;
using Verso.Infrastructure;
using Verso.Infrastructure.Sealing;
using Verso.Rendering.PdfCombine;

namespace Verso.Api.Tests;

/// <summary>
/// Real seals with synthetic certificates (ADR 0085): the signature, the checks before it, and the timestamp, against a timestamp server made here. No
/// certificate store is touched, and no PDF reader or outside validator is involved.
/// </summary>
public sealed class CertificatePdfSealsTests : IDisposable
{
    private const string SigningCertificateV2 = "1.2.840.113549.1.9.16.2.47";
    private const string TimestampToken = "1.2.840.113549.1.9.16.2.14";
    private const string SigningTime = "1.2.840.113549.1.9.5";
    private static readonly byte[] Pdf = MakePdf();

    private readonly List<IDisposable> _dispose = [];

    public void Dispose() => _dispose.ForEach(d => d.Dispose());

    private static byte[] MakePdf()
    {
        using var document = new PdfDocument();
        document.AddPage();
        using var stream = new MemoryStream();
        document.Save(stream, closeStream: false);
        return stream.ToArray();
    }

    private X509Certificate2 Certificate(int rsaBits = 3072, ECCurve? curve = null, X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature, int fromDays = -1, int toDays = 365, bool timestamping = false)
    {
        CertificateRequest request;
        if (curve is { } c)
        {
            var ecdsa = ECDsa.Create(c);
            _dispose.Add(ecdsa);
            request = new CertificateRequest("CN=Synthetic Bank Seal", ecdsa, HashAlgorithmName.SHA256);
        }
        else
        {
            var rsa = RSA.Create(rsaBits);
            _dispose.Add(rsa);
            request = new CertificateRequest("CN=Synthetic Bank Seal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }

        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        if (timestamping)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], critical: true));
        }

        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(fromDays), DateTimeOffset.UtcNow.AddDays(toDays));
        _dispose.Add(certificate);
        return certificate;
    }

    private sealed class Store(X509Certificate2? certificate, bool trustsTimestamp) : ISealCertificates
    {
        // A copy each time: the caller disposes it.
        public X509Certificate2? Find(StoreLocation location, string thumbprint) =>
            certificate is not null && certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(thumbprint, StringComparison.OrdinalIgnoreCase) ? new X509Certificate2(certificate) : null;

        public bool TrustsTimestamp(X509Certificate2 by, X509Certificate2Collection extra) => trustsTimestamp;
    }

    private sealed class TimestampServer(Func<byte[], byte[]> answer) : ITimestampClient
    {
        public Task<byte[]> AskAsync(Uri server, byte[] request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    private static CertificatePdfSeals Seals(X509Certificate2? certificate, Func<byte[], byte[]>? timestamp = null, bool trustsTimestamp = true, string? thumbprint = null, string? url = null)
    {
        var options = new SealingOptions();
        options.Seals["bank"] = new SealOptions
        {
            Thumbprint = thumbprint ?? certificate?.GetCertHashString(HashAlgorithmName.SHA256) ?? new string('0', 64),
            TimestampUrl = url ?? (timestamp is null ? "" : "http://timestamp.example.test/"),
            Workflows = ["invoices"],
        };
        return new CertificatePdfSeals(
            Options.Create(options), new PdfSharpSealer(), new Store(certificate, trustsTimestamp), new TimestampServer(timestamp ?? (_ => throw new InvalidOperationException("No timestamp was expected."))),
            TimeProvider.System, NullLogger<CertificatePdfSeals>.Instance);
    }

    private static Task<PdfSealResult> SealAsync(CertificatePdfSeals seals, string seal = "bank", string workflow = "invoices", byte[]? pdf = null) =>
        seals.SealAsync(new PdfSealRequest(pdf ?? Pdf, seal, workflow, "Issued by the bank"), CancellationToken.None);

    private static async Task<PdfSealException> FailsAsync(string code, CertificatePdfSeals seals, string seal = "bank", string workflow = "invoices", byte[]? pdf = null)
    {
        var ex = await Assert.ThrowsAsync<PdfSealException>(() => SealAsync(seals, seal, workflow, pdf));
        Assert.Equal(code, ex.Code);
        return ex;
    }

    private static SignedCms Check(byte[] sealedPdf)
    {
        var (content, signature) = new PdfSharpSealer().Read(sealedPdf);
        var cms = new SignedCms(new ContentInfo(content), detached: true);
        cms.Decode(signature);
        cms.CheckSignature(verifySignatureOnly: true);
        return cms;
    }

    /// <summary>What a timestamp server does with a request: signs the hash and nonce it got, with this time.</summary>
    private static byte[] Stamp(byte[] request, X509Certificate2 authority, TimeSpan? late = null, bool otherHash = false)
    {
        Assert.True(Rfc3161TimestampRequest.TryDecode(request, out var asked, out _));
        var hash = otherHash ? SHA256.HashData("other"u8) : asked!.GetMessageHash().ToArray();
        var info = new Rfc3161TimestampTokenInfo(new Oid("1.2.3.4"), asked!.HashAlgorithmId, hash, new byte[] { 1 }, DateTimeOffset.UtcNow + (late ?? TimeSpan.Zero), nonce: asked.GetNonce());
        var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()));
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, authority) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
        signer.SignedAttributes.Add(new AsnEncodedData(new Oid(SigningCertificateV2), CertificatePdfSeals.SigningCertificateV2(authority)));
        cms.ComputeSignature(signer);

        var writer = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                writer.WriteInteger(0); // granted
            }

            writer.WriteEncodedValue(cms.Encode());
        }

        return writer.Encode();
    }

    [Fact]
    public async Task Rsa_seal_verifies_and_one_changed_byte_breaks_it()
    {
        var certificate = Certificate();
        var result = await SealAsync(Seals(certificate));

        var cms = Check(result.Pdf);
        var attributes = cms.SignerInfos[0].SignedAttributes.Cast<CryptographicAttributeObject>().Select(a => a.Oid.Value).ToList();
        Assert.Contains(SigningCertificateV2, attributes);
        Assert.DoesNotContain(SigningTime, attributes); // PAdES forbids it
        Assert.Equal(certificate.RawData, cms.SignerInfos[0].Certificate!.RawData);
        Assert.Single(cms.Certificates);

        Assert.Equal("PAdES B-B", result.Level);
        Assert.Null(result.TimestampedAt);
        Assert.Equal("Synthetic Bank Seal", result.CertificateName);
        Assert.Equal(64, result.Thumbprint.Length);

        result.Pdf[60] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => Check(result.Pdf));
    }

    [Theory]
    [InlineData("nistP256")]
    [InlineData("nistP384")]
    public async Task Ecdsa_seal_verifies(string curve) => Check((await SealAsync(Seals(Certificate(curve: ECCurve.CreateFromFriendlyName(curve))))).Pdf);

    [Fact]
    public async Task Timestamp_is_kept_in_the_seal()
    {
        var authority = Certificate(timestamping: true);
        var result = await SealAsync(Seals(Certificate(), request => Stamp(request, authority)));

        Assert.Equal("PAdES B-T", result.Level);
        Assert.InRange(result.TimestampedAt!.Value, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(1));
        var unsigned = Assert.Single(Check(result.Pdf).SignerInfos[0].UnsignedAttributes.Cast<CryptographicAttributeObject>());
        Assert.Equal(TimestampToken, unsigned.Oid.Value);
    }

    [Fact]
    public async Task Bad_timestamp_never_gives_a_seal_without_one()
    {
        var certificate = Certificate();
        var authority = Certificate(timestamping: true);

        Assert.True((await FailsAsync("seal.timestamp_failed", Seals(certificate, _ => [1, 2, 3]))).Retryable);
        await FailsAsync("seal.timestamp_failed", Seals(certificate, r => Stamp(r, authority, otherHash: true)));
        await FailsAsync("seal.timestamp_failed", Seals(certificate, r => Stamp(r, authority, late: TimeSpan.FromHours(-2))));
        await FailsAsync("seal.timestamp_failed", Seals(certificate, r => Stamp(r, authority), trustsTimestamp: false));
        await FailsAsync("seal.not_configured", Seals(certificate, url: "ftp://timestamp.example.test/"));
        await FailsAsync("seal.not_configured", Seals(certificate, url: "https://user:secret@timestamp.example.test/"));
    }

    [Fact]
    public async Task Only_listed_workflows_may_use_a_seal()
    {
        var seals = Seals(Certificate());

        await FailsAsync("seal.workflow_not_allowed", seals, workflow: "other");
        await FailsAsync("seal.workflow_not_allowed", seals, workflow: "INVOICES");
        await FailsAsync("seal.not_configured", seals, seal: "other");
    }

    [Fact]
    public async Task Certificates_that_cant_be_used_are_refused()
    {
        await FailsAsync("seal.certificate_missing", Seals(null));
        await FailsAsync("seal.not_configured", Seals(null, thumbprint: "abc"));
        await FailsAsync("seal.certificate_expired", Seals(Certificate(fromDays: -10, toDays: -1)));
        await FailsAsync("seal.certificate_expired", Seals(Certificate(fromDays: 1)));
        await FailsAsync("seal.certificate_unsuitable", Seals(Certificate(rsaBits: 2048)));
        await FailsAsync("seal.certificate_unsuitable", Seals(Certificate(curve: ECCurve.NamedCurves.nistP521)));
        await FailsAsync("seal.certificate_unsuitable", Seals(Certificate(usage: X509KeyUsageFlags.KeyEncipherment)));

        var publicOnly = X509CertificateLoader.LoadCertificate(Certificate().RawData);
        _dispose.Add(publicOnly);
        await FailsAsync("seal.key_unavailable", Seals(publicOnly));
    }

    [Fact]
    public async Task Sealed_locked_and_unreadable_documents_are_refused()
    {
        var seals = Seals(Certificate());

        await FailsAsync("seal.already_signed", seals, pdf: (await SealAsync(seals)).Pdf);
        await FailsAsync("seal.protected_pdf", seals, pdf: new PdfSharpProtector().Protect(Pdf, new Verso.Rendering.PdfProtection("S3cret-Value", true, true)));
        await FailsAsync("seal.invalid_pdf", seals, pdf: "nothing"u8.ToArray());
    }

    [Fact]
    public void Settings_are_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sealing:Seals:bank:Thumbprint"] = "AB:CD",
            ["Sealing:Seals:bank:StoreLocation"] = "CurrentUser",
            ["Sealing:Seals:bank:TimestampUrl"] = "http://timestamp.example.test/",
            ["Sealing:Seals:bank:Workflows:0"] = "invoices",
            ["Sealing:Seals:bare:Thumbprint"] = "EF",
        }).Build();
        using var provider = new ServiceCollection().AddVersoSealing(configuration).BuildServiceProvider();
        var seals = provider.GetRequiredService<IOptions<SealingOptions>>().Value.Seals;

        Assert.Equal(("AB:CD", StoreLocation.CurrentUser, "http://timestamp.example.test/"), (seals["bank"].Thumbprint, seals["bank"].StoreLocation, seals["bank"].TimestampUrl));
        Assert.Equal(["invoices"], seals["bank"].Workflows);
        Assert.Equal(StoreLocation.LocalMachine, seals["bare"].StoreLocation);
        Assert.Empty(seals["bare"].Workflows); // none may use it
    }

    private sealed class Handler(HttpStatusCode status, byte[] answer) : HttpMessageHandler
    {
        public string? ContentType { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ContentType = request.Content!.Headers.ContentType!.MediaType;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(answer) });
        }
    }

    [Fact]
    public async Task Timestamp_requests_are_posted_and_bad_answers_can_be_retried()
    {
        var server = new Uri("http://timestamp.example.test/");
        using var good = new Handler(HttpStatusCode.OK, [7]);
        using var client = new HttpTimestampClient(good);
        Assert.Equal([7], await client.AskAsync(server, [1], CancellationToken.None));
        Assert.Equal("application/timestamp-query", good.ContentType);

        using var down = new Handler(HttpStatusCode.ServiceUnavailable, []);
        using var failing = new HttpTimestampClient(down);
        Assert.True((await Assert.ThrowsAsync<PdfSealException>(() => failing.AskAsync(server, [1], CancellationToken.None))).Retryable);

        using var huge = new Handler(HttpStatusCode.OK, new byte[70_000]);
        using var tooMuch = new HttpTimestampClient(huge);
        await Assert.ThrowsAsync<PdfSealException>(() => tooMuch.AskAsync(server, [1], CancellationToken.None));
    }
}
