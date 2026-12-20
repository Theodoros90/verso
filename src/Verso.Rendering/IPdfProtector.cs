namespace Verso.Rendering;

/// <summary>
/// Encrypts a PDF with a password to open it. The contract lives here (pure); the implementation (PDFsharp, in
/// Verso.Rendering.PdfCombine) is wired only in the Worker.
/// </summary>
public interface IPdfProtector
{
    /// <exception cref="PdfProtectException">The bytes can't be read as a PDF, or the PDF is already protected.</exception>
    byte[] Protect(byte[] pdf, PdfProtection options);
}

/// <param name="UserPassword">The password that opens the file.</param>
/// <param name="AllowPrint">Whether a reader may print.</param>
/// <param name="AllowCopy">Whether a reader may copy text and images.</param>
public sealed record PdfProtection(string UserPassword, bool AllowPrint, bool AllowCopy)
{
    /// <summary>Never prints the password, so a log line or a debugger view of the options can't leak it.</summary>
    public override string ToString() => $"PdfProtection {{ UserPassword = ***, AllowPrint = {AllowPrint}, AllowCopy = {AllowCopy} }}";
}

/// <summary>The PDF could not be protected. The message never holds a password.</summary>
public sealed class PdfProtectException(string message) : Exception(message);
