using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Signatures;

namespace Verso.Rendering.PdfCombine;

/// <summary>
/// Adds a signature with PDFsharp (ADR 0085). PDFsharp always writes the older format name <c>adbe.pkcs7.detached</c>, so the file is saved with an empty
/// signature first, the name is changed to PAdES' <c>ETSI.CAdES.detached</c> (the same length, so no offset moves), and only then is the file signed.
/// PDFsharp rewrites the whole file, which would break a signature already in it: such a file is refused.
/// </summary>
public sealed partial class PdfSharpSealer : IPdfSealer
{
    private const string PadesName = "ETSI.CAdES.detached";

    public async Task<byte[]> SealAsync(byte[] pdf, string reason, int maxSignatureBytes, Func<byte[], CancellationToken, Task<byte[]>> sign, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(sign);
        var file = await PrepareAsync(pdf, reason, maxSignatureBytes);

        var name = Single(PlainSubFilter(), file, "format name").Groups[1];
        Encoding.ASCII.GetBytes(PadesName).CopyTo(file, name.Index);

        var (signed, start, length) = Range(file);
        var signature = await sign(signed, ct);
        if (signature.Length * 2 > length)
        {
            throw new PdfSealFormatException(PdfSealProblem.BadResult, "The signature is larger than the room kept for it.");
        }

        file.AsSpan(start, length).Fill((byte)'0');
        Encoding.ASCII.GetBytes(Convert.ToHexString(signature)).CopyTo(file, start);
        return file;
    }

    public SealedPdfContent Read(byte[] sealedPdf)
    {
        ArgumentNullException.ThrowIfNull(sealedPdf);
        _ = Single(PadesSubFilter(), sealedPdf, "PAdES signature");
        var (signed, start, length) = Range(sealedPdf);
        byte[] signature;
        try
        {
            signature = Convert.FromHexString(Encoding.ASCII.GetString(sealedPdf, start, length));
        }
        catch (FormatException)
        {
            throw new PdfSealFormatException(PdfSealProblem.BadResult, "The signature in the file can't be read.");
        }

        using var document = Open(sealedPdf);
        return document.PageCount == 0
            ? throw new PdfSealFormatException(PdfSealProblem.BadResult, "The sealed file has no pages.")
            : new SealedPdfContent(signed, signature);
    }

    private static async Task<byte[]> PrepareAsync(byte[] pdf, string reason, int maxSignatureBytes)
    {
        using var document = Open(pdf);

        // The document's own objects, not its bytes: a signature may sit in a compressed object stream.
        if (document.Internals.GetAllObjects().OfType<PdfDictionary>().Any(d => d.Elements.ContainsKey("/ByteRange")))
        {
            throw new PdfSealFormatException(PdfSealProblem.AlreadySigned, "The document already has a signature.");
        }

        if (document.PageCount == 0)
        {
            throw new PdfSealFormatException(PdfSealProblem.Unreadable, "The document has no pages.");
        }

        DigitalSignatureHandler.ForDocument(document, new EmptySigner(maxSignatureBytes), new DigitalSignatureOptions { Reason = reason ?? "", AppName = "Verso", PageIndex = 0 });
        using var stream = new MemoryStream();
        await document.SaveAsync(stream, closeStream: false);
        return stream.ToArray();
    }

    private static PdfDocument Open(byte[] pdf)
    {
        // An encrypted file names its encryption in the trailer, which is never compressed.
        if (EncryptEntry().IsMatch(Encoding.Latin1.GetString(pdf)))
        {
            throw new PdfSealFormatException(PdfSealProblem.Protected, "The document is protected.");
        }

        try
        {
            return PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Modify);
        }
        catch (Exception ex) when (ex is PdfReaderException or InvalidOperationException or NotSupportedException or ArgumentException or IOException)
        {
            throw new PdfSealFormatException(PdfSealProblem.Unreadable, "The document can't be read as a PDF.");
        }
    }

    /// <summary>The bytes the signature covers, and where its hex digits stand. The range must be the whole file but the signature.</summary>
    private static (byte[] Signed, int Start, int Length) Range(byte[] file)
    {
        var range = Single(ByteRange(), file, "byte range");
        var n = new int[4];
        for (var i = 0; i < 4; i++)
        {
            if (!int.TryParse(range.Groups[i + 1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n[i]))
            {
                throw new PdfSealFormatException(PdfSealProblem.BadResult, "The signature's byte range can't be read.");
            }
        }

        var end = n[2];
        if (n[0] != 0 || n[1] <= 0 || n[1] >= file.Length || end < n[1] + 2 || end >= file.Length || end + n[3] != file.Length || file[n[1]] != (byte)'<' || file[end - 1] != (byte)'>')
        {
            throw new PdfSealFormatException(PdfSealProblem.BadResult, "The signature doesn't cover the whole file.");
        }

        return ([.. file.AsSpan(0, n[1]), .. file.AsSpan(end)], n[1] + 1, end - n[1] - 2);
    }

    /// <summary>Exactly one match, so text in a page that looks like a signature can never be taken for the real one.</summary>
    private static Match Single(Regex pattern, byte[] file, string what)
    {
        var matches = pattern.Matches(Encoding.Latin1.GetString(file)); // one character per byte: positions are offsets
        return matches.Count == 1 ? matches[0] : throw new PdfSealFormatException(PdfSealProblem.BadResult, $"The file must have exactly one {what}.");
    }

    [GeneratedRegex(@"/SubFilter\s*/(adbe\.pkcs7\.detached)(?![A-Za-z0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex PlainSubFilter();

    [GeneratedRegex(@"/SubFilter\s*/ETSI\.CAdES\.detached(?![A-Za-z0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex PadesSubFilter();

    [GeneratedRegex(@"/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex ByteRange();

    [GeneratedRegex(@"/Encrypt\s*(\d+\s+\d+\s+R|<<)", RegexOptions.CultureInvariant)]
    private static partial Regex EncryptEntry();

    /// <summary>Only makes PDFsharp keep the room; the real signature is written afterwards.</summary>
    private sealed class EmptySigner(int size) : IDigitalSigner
    {
        public string CertificateName => "Verso";

        public Task<int> GetSignatureSizeAsync() => Task.FromResult(size);

        public Task<byte[]> GetSignatureAsync(Stream stream) => Task.FromResult(new byte[size]);
    }
}
