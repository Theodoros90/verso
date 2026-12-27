namespace Verso.Rendering;

/// <summary>
/// Puts a signature into a PDF (Seal PDF, ADR 0085). Only the PDF side: what is signed, and with which key, is the caller's. The contract lives here
/// (pure); the implementation (PDFsharp, in Verso.Rendering.PdfCombine) is wired only in the Worker.
/// </summary>
public interface IPdfSealer
{
    /// <summary>A copy of the PDF with one invisible PAdES signature over the whole file.</summary>
    /// <param name="pdf">An open PDF without any signature.</param>
    /// <param name="reason">Text for the signature's details; empty for none.</param>
    /// <param name="maxSignatureBytes">The room kept for the signature.</param>
    /// <param name="sign">Gets the bytes to sign and gives the detached CMS signature.</param>
    /// <param name="ct">Stops the work.</param>
    /// <exception cref="PdfSealFormatException">The PDF can't be sealed: see <see cref="PdfSealFormatException.Problem"/>.</exception>
    Task<byte[]> SealAsync(byte[] pdf, string reason, int maxSignatureBytes, Func<byte[], CancellationToken, Task<byte[]>> sign, CancellationToken ct);

    /// <summary>Reads the one signature of a sealed PDF back from the file.</summary>
    /// <exception cref="PdfSealFormatException">There isn't exactly one PAdES signature over the whole file, or the file can't be opened.</exception>
    SealedPdfContent Read(byte[] sealedPdf);
}

/// <param name="Content">Every byte of the file except the signature itself.</param>
/// <param name="Signature">The detached CMS signature, with the zeros that fill its room.</param>
public sealed record SealedPdfContent(byte[] Content, byte[] Signature);

public enum PdfSealProblem
{
    /// <summary>Not a PDF, or a damaged one.</summary>
    Unreadable,

    /// <summary>Encrypted.</summary>
    Protected,

    /// <summary>It already holds a signature, which sealing would break.</summary>
    AlreadySigned,

    /// <summary>The sealed file isn't what it should be.</summary>
    BadResult,
}

public sealed class PdfSealFormatException(PdfSealProblem problem, string message) : Exception(message)
{
    public PdfSealProblem Problem { get; } = problem;
}
