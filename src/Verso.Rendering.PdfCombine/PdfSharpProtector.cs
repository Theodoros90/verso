using System.Security.Cryptography;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Verso.Rendering.PdfCombine;

/// <summary>Encrypts a PDF with AES-256: the given password opens it, the owner password is random and thrown away.</summary>
public sealed class PdfSharpProtector : IPdfProtector
{
    private const string OwnerAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    public byte[] Protect(byte[] pdf, PdfProtection options)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(options.UserPassword))
        {
            throw new ArgumentException("A password to open the document is required.", nameof(options));
        }

        PdfDocument document;
        try
        {
            document = PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Modify);
        }
        catch (Exception ex) when (ex is PdfReaderException or InvalidOperationException or NotSupportedException or ArgumentException or IOException)
        {
            throw new PdfProtectException("The document can't be read as a PDF, or it is already protected.");
        }

        using (document)
        {
            var security = document.SecuritySettings;
            security.UserPassword = options.UserPassword;
            security.OwnerPassword = RandomNumberGenerator.GetString(OwnerAlphabet, 32);
            security.PermitPrint = options.AllowPrint;
            security.PermitFullQualityPrint = options.AllowPrint;
            security.PermitExtractContent = options.AllowCopy;
            security.PermitModifyDocument = false;
            security.PermitAnnotations = false;
            security.PermitAssembleDocument = false;
            security.PermitFormsFill = false;
            document.SecurityHandler.SetEncryptionToV5(true);

            using var stream = new MemoryStream();
            document.Save(stream, closeStream: false);
            return stream.ToArray();
        }
    }
}
