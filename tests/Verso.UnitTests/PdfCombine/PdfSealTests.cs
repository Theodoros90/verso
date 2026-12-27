using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Verso.Rendering;
using Verso.Rendering.PdfCombine;

namespace Verso.UnitTests.PdfCombine;

/// <summary>The PDF side of Seal PDF (ADR 0085): where the signature goes and what it covers. The signature itself is covered by CertificatePdfSealsTests.</summary>
public sealed class PdfSealTests
{
    private static readonly byte[] Mark = [0xDE, 0xAD, 0xBE, 0xEF];

    private static byte[] Pdf()
    {
        using var document = new PdfDocument();
        document.AddPage();
        document.AddPage();
        using var stream = new MemoryStream();
        document.Save(stream, closeStream: false);
        return stream.ToArray();
    }

    private static Task<byte[]> SealAsync(byte[] pdf, Func<byte[], byte[]>? sign = null) =>
        new PdfSharpSealer().SealAsync(pdf, "Issued (by) the bank", 100, (content, _) => Task.FromResult(sign?.Invoke(content) ?? Mark), CancellationToken.None);

    private static async Task<PdfSealProblem> ProblemAsync(byte[] pdf, Func<byte[], byte[]>? sign = null) =>
        (await Assert.ThrowsAsync<PdfSealFormatException>(() => SealAsync(pdf, sign))).Problem;

    [Fact]
    public async Task Sealed_pdf_is_pades_covers_the_whole_file_and_still_opens()
    {
        byte[]? signed = null;
        var result = await SealAsync(Pdf(), content => { signed = content; return Mark; });

        var text = Encoding.Latin1.GetString(result);
        Assert.Contains("/ETSI.CAdES.detached", text, StringComparison.Ordinal);
        Assert.DoesNotContain("adbe.pkcs7.detached", text, StringComparison.Ordinal);

        var read = new PdfSharpSealer().Read(result);
        Assert.Equal(signed, read.Content); // what was signed is what a reader checks
        Assert.Equal(Mark, read.Signature[..4]);
        Assert.All(read.Signature[4..], b => Assert.Equal(0, b));
        Assert.Equal(result.Length, read.Content.Length + (read.Signature.Length * 2) + 2);

        using var opened = PdfReader.Open(new MemoryStream(result), PdfDocumentOpenMode.Import);
        Assert.Equal(2, opened.PageCount);
    }

    [Fact]
    public async Task A_sealed_pdf_is_never_sealed_again() => Assert.Equal(PdfSealProblem.AlreadySigned, await ProblemAsync(await SealAsync(Pdf())));

    [Fact]
    public async Task A_locked_pdf_is_refused() =>
        Assert.Equal(PdfSealProblem.Protected, await ProblemAsync(new PdfSharpProtector().Protect(Pdf(), new PdfProtection("S3cret-Value", true, true))));

    [Fact]
    public async Task Other_bytes_are_refused() => Assert.Equal(PdfSealProblem.Unreadable, await ProblemAsync("not a pdf"u8.ToArray()));

    [Fact]
    public async Task A_signature_larger_than_its_room_is_refused() => Assert.Equal(PdfSealProblem.BadResult, await ProblemAsync(Pdf(), _ => new byte[10_000]));

    [Fact]
    public async Task Reading_refuses_bytes_added_after_the_seal()
    {
        var result = await SealAsync(Pdf());

        Assert.Equal(PdfSealProblem.BadResult, Assert.Throws<PdfSealFormatException>(() => new PdfSharpSealer().Read([.. result, .. "\n% more"u8])).Problem);
        Assert.Equal(PdfSealProblem.BadResult, Assert.Throws<PdfSealFormatException>(() => new PdfSharpSealer().Read(Pdf())).Problem);
    }
}
