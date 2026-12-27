namespace Verso.Application.Sealing;

/// <summary>
/// Seals a PDF with one of the certificates the administrator set up on this Worker (<c>Sealing:Seals</c>, ADR 0085). The engine only names a seal; the
/// certificate and its key stay with Windows.
/// </summary>
public interface IPdfSeals
{
    /// <exception cref="PdfSealException">The document wasn't sealed; there is never an unsealed or weaker result instead.</exception>
    Task<PdfSealResult> SealAsync(PdfSealRequest request, CancellationToken ct);
}

/// <param name="Pdf">The document.</param>
/// <param name="Seal">The seal's key.</param>
/// <param name="WorkflowKey">The workflow that asks: only the ones the administrator listed for the seal may use it.</param>
/// <param name="Reason">Text for the signature's details, or empty.</param>
public sealed record PdfSealRequest(byte[] Pdf, string Seal, string WorkflowKey, string Reason);

/// <param name="Pdf">The sealed document.</param>
/// <param name="CertificateName">The certificate's name as a reader shows it.</param>
/// <param name="Thumbprint">Its SHA-256 thumbprint, 64 lower-case hex characters.</param>
/// <param name="CertificateExpires">When it stops being valid.</param>
/// <param name="TimestampedAt">What the timestamp server said, or null without one.</param>
public sealed record PdfSealResult(byte[] Pdf, string CertificateName, string Thumbprint, DateTimeOffset CertificateExpires, DateTimeOffset? TimestampedAt)
{
    /// <summary>The PAdES level: B-T with a timestamp, B-B without.</summary>
    public string Level => TimestampedAt is null ? "PAdES B-B" : "PAdES B-T";
}

/// <summary>Verso's own words, never a certificate store's or a server's.</summary>
public sealed class PdfSealException(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}
