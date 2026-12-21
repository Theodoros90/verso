using Verso.Rendering;
using Verso.Rendering.PdfCombine;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace Verso.Pdf.Tests;

/// <summary>A second reader opens what Protect PDF (ADR 0056) locks: PdfPig, not PDFsharp, reads the AES-256 file with the password, and refuses it without.</summary>
public sealed class ProtectedPdfPigTests
{
    private static byte[] Locked(string password)
    {
        using var document = new PdfSharp.Pdf.PdfDocument();
        document.AddPage();
        document.AddPage();
        using var stream = new MemoryStream();
        document.Save(stream, closeStream: false);
        return new PdfSharpProtector().Protect(stream.ToArray(), new PdfProtection(password, true, false));
    }

    [Theory]
    [InlineData("S3cret-Value")]
    [InlineData("Ünïcødé-Pass1")]
    public void PdfPig_opens_the_locked_copy_with_the_password(string password)
    {
        var bytes = Locked(password);

        using var opened = PdfDocument.Open(bytes, new ParsingOptions { Password = password });
        Assert.Equal(2, opened.NumberOfPages);
        Assert.ThrowsAny<PdfDocumentEncryptedException>(() => PdfDocument.Open(bytes, new ParsingOptions { Password = "wrong-password" }));
    }
}
