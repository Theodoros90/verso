using System.Security.Cryptography.X509Certificates;

namespace Verso.Infrastructure.Sealing;

/// <summary>One seal: a certificate in this server's Windows certificate store, and the workflows that may use it.</summary>
public sealed class SealOptions
{
    /// <summary>The certificate's SHA-256 thumbprint; spaces and colons are ignored.</summary>
    public string Thumbprint { get; set; } = "";

    /// <summary><c>LocalMachine</c> (default) or <c>CurrentUser</c>, the store of the Worker's own service account.</summary>
    public StoreLocation StoreLocation { get; set; } = StoreLocation.LocalMachine;

    /// <summary>An RFC 3161 timestamp server, or empty for none. It gets a hash of the signature, never the document.</summary>
    public string TimestampUrl { get; set; } = "";

    /// <summary>The keys of the workflows that may use the seal. Empty: none may.</summary>
    public IReadOnlyList<string> Workflows { get; set; } = [];
}

/// <summary>Configuration section <c>Sealing</c> (Worker only, ADR 0085). Authors in the designer only name a key.</summary>
public sealed class SealingOptions
{
    public const string Section = "Sealing";

    public Dictionary<string, SealOptions> Seals { get; } = new(StringComparer.Ordinal);
}
