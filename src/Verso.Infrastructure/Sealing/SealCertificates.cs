using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Verso.Infrastructure.Sealing;

/// <summary>Where seal certificates and the issuers this server trusts come from; a seam for tests, which have no certificate store of their own.</summary>
public interface ISealCertificates
{
    /// <summary>The certificate with this SHA-256 thumbprint (lower-case hex), or null. The caller disposes it.</summary>
    X509Certificate2? Find(StoreLocation location, string thumbprint);

    /// <summary>Whether this server trusts the timestamp server's certificate for timestamping.</summary>
    bool TrustsTimestamp(X509Certificate2 certificate, X509Certificate2Collection extra);
}

/// <summary>The Windows certificate stores. Nothing is downloaded: issuers must be installed on the server.</summary>
public sealed class WindowsSealCertificates : ISealCertificates
{
    private const string TimeStampingUsage = "1.3.6.1.5.5.7.3.8";

    public X509Certificate2? Find(StoreLocation location, string thumbprint)
    {
        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        X509Certificate2? found = null;
        foreach (var certificate in store.Certificates)
        {
            if (found is null && string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                found = certificate;
            }
            else
            {
                certificate.Dispose();
            }
        }

        return found;
    }

    public bool TrustsTimestamp(X509Certificate2 certificate, X509Certificate2Collection extra)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // Worker servers have no internet access
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(TimeStampingUsage));
        chain.ChainPolicy.ExtraStore.AddRange(extra);
        return chain.Build(certificate);
    }
}
