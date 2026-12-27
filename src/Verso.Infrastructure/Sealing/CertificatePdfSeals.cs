using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Verso.Application.Sealing;
using Verso.Rendering;

namespace Verso.Infrastructure.Sealing;

/// <summary>
/// Seals PDFs with a certificate from the Windows store (ADR 0085): a detached CMS signature with the signing-certificate attribute PAdES asks for, and a
/// timestamp when the seal has a server for it. The private key is only ever used through Windows; it is never read, kept or logged.
/// </summary>
public sealed partial class CertificatePdfSeals(
    IOptions<SealingOptions> options, IPdfSealer sealer, ISealCertificates certificates, ITimestampClient timestamps, TimeProvider clock, ILogger<CertificatePdfSeals> logger) : IPdfSeals
{
    /// <summary>From how long before a certificate ends the Worker's log says so.</summary>
    public static readonly TimeSpan ExpiryWarning = TimeSpan.FromDays(60);

    /// <summary>How far a timestamp may be from this server's clock.</summary>
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromMinutes(10);

    private const int SignatureRoom = 24_000;
    private const int MinRsaBits = 3072;
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";
    private const string SigningCertificateV2Oid = "1.2.840.113549.1.9.16.2.47";
    private const string TimestampTokenOid = "1.2.840.113549.1.9.16.2.14";
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const string P384Oid = "1.3.132.0.34";

    internal static PdfSealException TimestampFailed() => new("seal.timestamp_failed", "The timestamp server didn't give a valid answer, so the document was not sealed.", retryable: true);

    public async Task<PdfSealResult> SealAsync(PdfSealRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!options.Value.Seals.TryGetValue(request.Seal, out var seal))
        {
            throw new PdfSealException("seal.not_configured", $"The seal '{request.Seal}' isn't set up on this server (Sealing:Seals).");
        }

        if (!seal.Workflows.Contains(request.WorkflowKey, StringComparer.Ordinal))
        {
            throw new PdfSealException("seal.workflow_not_allowed", $"The workflow '{request.WorkflowKey}' may not use the seal '{request.Seal}'. An administrator lists the workflows that may (Sealing:Seals:{request.Seal}:Workflows).");
        }

        using var certificate = Load(request.Seal, seal);
        var expires = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (expires - clock.GetUtcNow() < ExpiryWarning)
        {
            LogExpiring(logger, request.Seal, expires);
        }

        DateTimeOffset? stampedAt = null;
        try
        {
            var result = await sealer.SealAsync(request.Pdf, request.Reason, SignatureRoom, async (content, token) =>
            {
                var cms = Sign(content, certificate);
                if (seal.TimestampUrl.Length > 0)
                {
                    stampedAt = await StampAsync(cms, seal, token);
                }

                return cms.Encode();
            }, ct);
            Verify(result, certificate, stampedAt is not null);
            return new PdfSealResult(result, certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), Thumbprint(certificate), expires, stampedAt);
        }
        catch (PdfSealFormatException ex)
        {
            throw ex.Problem switch
            {
                PdfSealProblem.AlreadySigned => new PdfSealException("seal.already_signed", "The document already has a signature, which sealing would break. Seal it before anything else signs it, or seal another document."),
                PdfSealProblem.Protected => new PdfSealException("seal.protected_pdf", "The document is locked with a password, so it can't be sealed."),
                PdfSealProblem.Unreadable => new PdfSealException("seal.invalid_pdf", "The document can't be read as a PDF."),
                _ => NotVerified(),
            };
        }
    }

    /// <summary>What is wrong with each configured seal, for the Worker's start-up log. Uses no key.</summary>
    public void LogSetup()
    {
        foreach (var (key, seal) in options.Value.Seals)
        {
            try
            {
                using var certificate = Load(key, seal);
                var expires = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                if (expires - clock.GetUtcNow() < ExpiryWarning)
                {
                    LogExpiring(logger, key, expires);
                }
            }
            catch (PdfSealException ex)
            {
                LogUnusable(logger, key, ex.Code, ex.Message);
            }
        }
    }

    /// <summary>The seal's certificate once it is known to be usable: found, with a key, in its dates, meant for signing and strong enough.</summary>
    private X509Certificate2 Load(string key, SealOptions seal)
    {
        var thumbprint = new string([.. seal.Thumbprint.Where(char.IsAsciiHexDigit)]).ToLowerInvariant();
        if (thumbprint.Length != 64)
        {
            throw new PdfSealException("seal.not_configured", $"The seal '{key}' needs the certificate's SHA-256 thumbprint, 64 hex characters (Sealing:Seals:{key}:Thumbprint).");
        }

        if (seal.TimestampUrl.Length > 0 && TimestampServer(seal) is null)
        {
            throw new PdfSealException("seal.not_configured", $"The timestamp server of the seal '{key}' must be an http or https address without a user name (Sealing:Seals:{key}:TimestampUrl).");
        }

        X509Certificate2? certificate;
        try
        {
            certificate = certificates.Find(seal.StoreLocation, thumbprint);
        }
        catch (CryptographicException)
        {
            certificate = null; // the store can't be opened: the certificate is as good as missing
        }

        if (certificate is null)
        {
            throw new PdfSealException("seal.certificate_missing", $"The certificate of the seal '{key}' isn't in this server's certificate store ({seal.StoreLocation}, Personal).");
        }

        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            {
                throw new PdfSealException("seal.certificate_expired", $"The certificate of the seal '{key}' has expired or isn't valid yet.");
            }

            if (!IsSuitable(certificate))
            {
                throw new PdfSealException("seal.certificate_unsuitable", $"The certificate of the seal '{key}' can't be used: it must allow digital signatures and have an RSA key of at least {MinRsaBits} bits or an ECDSA P-256 or P-384 key.");
            }

            if (!certificate.HasPrivateKey)
            {
                throw KeyUnavailable();
            }

            return certificate;
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    private static bool IsSuitable(X509Certificate2 certificate)
    {
        var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (usage is not null && (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) == 0)
        {
            return false;
        }

        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return rsa.KeySize >= MinRsaBits;
        }

        using var ecdsa = certificate.GetECDsaPublicKey();
        return ecdsa?.ExportParameters(false).Curve.Oid.Value is { } curve ? curve is P256Oid or P384Oid
            : ecdsa?.KeySize is 256 or 384;
    }

    private static SignedCms Sign(byte[] content, X509Certificate2 certificate)
    {
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate) { DigestAlgorithm = new Oid(Sha256Oid), IncludeOption = X509IncludeOption.None };
        signer.Certificates.Add(certificate);
        AddIssuers(signer.Certificates, certificate);
        signer.SignedAttributes.Add(new AsnEncodedData(new Oid(SigningCertificateV2Oid), SigningCertificateV2(certificate)));

        // No signing-time attribute: PAdES forbids it (the PDF's own signature entry has the time).
        var cms = new SignedCms(new ContentInfo(content), detached: true);
        try
        {
            cms.ComputeSignature(signer, silent: true); // never a PIN window on a server
        }
        catch (CryptographicException)
        {
            throw KeyUnavailable();
        }

        return cms;
    }

    /// <summary>The issuers installed on this server, so a reader can follow the chain; never the root, and nothing downloaded.</summary>
    private static void AddIssuers(X509Certificate2Collection into, X509Certificate2 certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.Build(certificate); // whether Windows trusts it doesn't matter here: the recipient's reader decides
        foreach (var element in chain.ChainElements.Skip(1))
        {
            if (!element.Certificate.SubjectName.RawData.AsSpan().SequenceEqual(element.Certificate.IssuerName.RawData))
            {
                into.Add(element.Certificate);
            }
        }
    }

    /// <summary>RFC 5035: SigningCertificateV2 with one ESSCertIDv2, the SHA-256 (its default algorithm) of the certificate.</summary>
    internal static byte[] SigningCertificateV2(X509Certificate2 certificate)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        {
            writer.WriteOctetString(SHA256.HashData(certificate.RawData));
        }

        return writer.Encode();
    }

    private async Task<DateTimeOffset> StampAsync(SignedCms cms, SealOptions seal, CancellationToken ct)
    {
        var signer = cms.SignerInfos[0];
        var request = Rfc3161TimestampRequest.CreateFromSignerInfo(signer, HashAlgorithmName.SHA256, requestSignerCertificates: true, nonce: RandomNumberGenerator.GetBytes(16));
        var answer = await timestamps.AskAsync(TimestampServer(seal)!, request.Encode(), ct);
        try
        {
            var token = request.ProcessResponse(answer, out _); // checks the status, the hash and the nonce
            var time = token.TokenInfo.Timestamp;
            var included = token.AsSignedCms().Certificates;
            if (!token.VerifySignatureForSignerInfo(signer, out var by, included) || by is null
                || (time - clock.GetUtcNow()).Duration() > TimestampTolerance || !certificates.TrustsTimestamp(by, included))
            {
                throw TimestampFailed();
            }

            signer.AddUnsignedAttribute(new AsnEncodedData(new Oid(TimestampTokenOid), token.AsSignedCms().Encode()));
            return time;
        }
        catch (CryptographicException)
        {
            throw TimestampFailed();
        }
    }

    /// <summary>Reads the finished file as a recipient would: the signature must match its bytes and be this certificate's.</summary>
    private void Verify(byte[] sealedPdf, X509Certificate2 certificate, bool stamped)
    {
        var (signed, signature) = sealer.Read(sealedPdf);
        try
        {
            var cms = new SignedCms(new ContentInfo(signed), detached: true);
            cms.Decode(signature);
            cms.CheckSignature(verifySignatureOnly: true);
            var signer = cms.SignerInfos.Count == 1 ? cms.SignerInfos[0] : throw NotVerified();
            if (signer.Certificate?.RawData.AsSpan().SequenceEqual(certificate.RawData) != true
                || signer.UnsignedAttributes.Cast<CryptographicAttributeObject>().Any(a => a.Oid.Value == TimestampTokenOid) != stamped)
            {
                throw NotVerified();
            }
        }
        catch (CryptographicException)
        {
            throw NotVerified();
        }
    }

    private static Uri? TimestampServer(SealOptions seal) =>
        Uri.TryCreate(seal.TimestampUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.UserInfo.Length == 0 ? uri : null;

    private static string Thumbprint(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();

    private static PdfSealException KeyUnavailable() => new("seal.key_unavailable", "The seal's private key can't be used: it is missing, or the Worker's service account has no permission to use it.");

    private static PdfSealException NotVerified() => new("seal.verification_failed", "The sealed document didn't pass Verso's own check, so it was not kept.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "The certificate of the seal {Seal} ends on {Expires:yyyy-MM-dd}. Install a new one and change its thumbprint in Sealing:Seals before then.")]
    private static partial void LogExpiring(ILogger logger, string seal, DateTimeOffset expires);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The seal {Seal} can't be used ({Code}): {Problem} Seal PDF steps that use it will fail.")]
    private static partial void LogUnusable(ILogger logger, string seal, string code, string problem);
}
