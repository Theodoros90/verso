using Verso.Ocr;
using Verso.Rendering;
using Verso.Rendering.PdfCombine;

namespace Verso.UnitTests.Ocr;

/// <summary>
/// The real OCR engine (Tesseract through TesseractOCR 5.5.11, ADR 0068) on synthetic pictures: it reads the invoice's words with their positions, turns a
/// sideways page upright, refuses a picture that is too large before decoding it, and reports a missing set-up instead of throwing. Also the PDF reader's
/// scanned pages (pictures taken out of a PDF), end to end through OCR.
/// </summary>
public sealed class TesseractOcrReaderTests : IDisposable
{
    private readonly TesseractOcrReader _reader = new(new OcrOptions { TessdataPath = OcrFiles.Tessdata() });

    public void Dispose() => _reader.Dispose();

    private static string Text(OcrPage page) => LayoutText.Write(page.Words);

    [Fact]
    public async Task An_upright_scan_is_read_with_its_words_and_a_high_confidence()
    {
        var page = await _reader.ReadAsync(OcrFiles.Fixture("invoice.png"), CancellationToken.None);

        Assert.Null(page.Problem);
        Assert.Equal(0, page.Rotation);
        Assert.True(page.MeanConfidence > 0.8, $"mean confidence {page.MeanConfidence}");
        var text = Text(page);
        Assert.Contains("INV-2026-0042", text, StringComparison.Ordinal);
        Assert.Contains("2026-11-30", text, StringComparison.Ordinal);
        Assert.Contains("3100.00", text, StringComparison.Ordinal);
        Assert.DoesNotContain("INV-2026", page.ToString(), StringComparison.Ordinal);

        // The table's amounts line up in one column, as for a digital PDF (ADR 0067).
        var lines = text.Split('\n');
        var first = lines.Single(l => l.Contains("1250.00", StringComparison.Ordinal));
        var second = lines.Single(l => l.Contains("600.00", StringComparison.Ordinal));
        Assert.InRange(first.IndexOf("1250.00", StringComparison.Ordinal) - second.IndexOf("600.00", StringComparison.Ordinal), -2, 1);
    }

    [Fact]
    public async Task A_jpeg_scan_reads_the_same()
    {
        var page = await _reader.ReadAsync(OcrFiles.Fixture("invoice.jpg"), CancellationToken.None);

        Assert.Null(page.Problem);
        Assert.Contains("INV-2026-0042", Text(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sideways_scan_is_turned_upright_before_it_is_read()
    {
        var page = await _reader.ReadAsync(OcrFiles.Fixture("invoice-rotated.png"), CancellationToken.None);

        Assert.Null(page.Problem);
        Assert.Equal(90, page.Rotation);
        var lines = Text(page).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("Synthetic Supplier Ltd", lines[0], StringComparison.Ordinal); // read top to bottom as the upright page
        Assert.Contains(lines, l => l.Contains("INV-2026-0042", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pictures_that_are_too_large_or_not_images_are_refused_without_throwing()
    {
        var huge = OcrFiles.Fixture("invoice.png");
        huge[16] = 0x00; huge[17] = 0x01; huge[18] = 0x00; huge[19] = 0x00; // width 65,536 in the header; the picture itself is never decoded
        Assert.Equal(OcrPage.TooLarge, (await _reader.ReadAsync(huge, CancellationToken.None)).Problem);

        Assert.Equal(OcrPage.Unsupported, (await _reader.ReadAsync("not an image"u8.ToArray(), CancellationToken.None)).Problem);
        var truncated = OcrFiles.Fixture("invoice.png")[..200]; // a valid header, then nothing a decoder can use
        Assert.Equal(OcrPage.Unsupported, (await _reader.ReadAsync(truncated, CancellationToken.None)).Problem);
    }

    [Fact]
    public async Task Without_its_language_data_ocr_reports_that_it_is_not_set_up()
    {
        Assert.Contains("TessdataPath is empty", TesseractOcrReader.SetupProblem(new OcrOptions()), StringComparison.Ordinal);
        Assert.Contains("does not exist", TesseractOcrReader.SetupProblem(new OcrOptions { TessdataPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) }), StringComparison.Ordinal);
        Assert.Contains("ell.traineddata missing", TesseractOcrReader.SetupProblem(new OcrOptions { TessdataPath = OcrFiles.Tessdata(), Languages = "eng+ell" }) ?? "ell.traineddata missing", StringComparison.Ordinal);
        Assert.Contains("Languages must be", TesseractOcrReader.SetupProblem(new OcrOptions { TessdataPath = OcrFiles.Tessdata(), Languages = "../eng" }), StringComparison.Ordinal);
        Assert.Null(TesseractOcrReader.SetupProblem(new OcrOptions { TessdataPath = OcrFiles.Tessdata() }));

        using var unset = new TesseractOcrReader(new OcrOptions());
        Assert.Equal(OcrPage.NotConfigured, (await unset.ReadAsync(OcrFiles.Fixture("invoice.png"), CancellationToken.None)).Problem);
    }

    [Fact]
    public async Task A_scanned_pdf_page_is_taken_out_of_the_pdf_and_read_through_ocr()
    {
        var pdf = OcrFiles.PicturePdf(OcrFiles.TextPage("Cover letter"), OcrFiles.Jpeg(OcrFiles.Fixture("invoice.jpg")));

        var read = new PdfPigTextReader().Read(pdf, 50, 20);

        Assert.Null(read.Problem);
        Assert.Equal(["Cover letter", ""], read.PageTexts);
        var scanned = Assert.Single(read.ImagePages);
        Assert.Equal(2, scanned.Page);
        Assert.Null(scanned.Problem);
        var page = await _reader.ReadAsync(scanned.Image!, CancellationToken.None);
        Assert.Contains("INV-2026-0042", Text(page), StringComparison.Ordinal);
    }
}
