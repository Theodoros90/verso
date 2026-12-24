using System.Buffers.Binary;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Rendering;

namespace Verso.UnitTests.Ocr;

/// <summary>The pure parts of OCR (ADR 0068): image sizes read from headers before decoding, OCR words written as lined-up text, and the review issues.</summary>
public sealed class ImageHeaderAndLayoutTests
{
    private static byte[] PngHeader(uint width, uint height)
    {
        var bytes = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    [Fact]
    public void The_size_of_a_png_and_a_jpeg_is_read_from_the_header()
    {
        Assert.True(ImageHeader.TryRead(OcrFiles.Fixture("invoice.png"), out var format, out var width, out var height));
        Assert.Equal((ImageHeader.Png, 1600, 1000), (format, width, height));

        Assert.True(ImageHeader.TryRead(OcrFiles.Fixture("invoice.jpg"), out format, out width, out height));
        Assert.Equal((ImageHeader.Jpeg, 1600, 1000), (format, width, height));

        Assert.True(ImageHeader.TryRead(OcrFiles.Fixture("invoice-rotated.png"), out _, out width, out height));
        Assert.Equal((1000, 1600), (width, height));
    }

    [Fact]
    public void Anything_else_has_no_size_and_huge_sizes_are_outside_the_limits()
    {
        Assert.False(ImageHeader.TryRead("%PDF-1.7"u8, out _, out _, out _));
        Assert.False(ImageHeader.TryRead([], out _, out _, out _));
        Assert.False(ImageHeader.TryRead([0xFF, 0xD8, 0xFF, 0xD9], out _, out _, out _)); // a JPEG that ends before any frame header
        Assert.False(ImageHeader.TryRead(PngHeader(0, 10), out _, out _, out _));

        Assert.True(ImageHeader.TryRead(PngHeader(20_000, 20_000), out _, out var w, out var h)); // read, not decoded...
        Assert.False(ImageHeader.WithinLimits(w, h)); // ...and refused
        Assert.False(ImageHeader.WithinLimits(9_000, 9_000)); // 81 megapixels
        Assert.False(ImageHeader.WithinLimits(10_001, 100));
        Assert.True(ImageHeader.WithinLimits(2_480, 3_508)); // A4 at 300 DPI
    }

    [Fact]
    public void Ocr_words_are_written_with_their_columns_lined_up()
    {
        LayoutWord Word(string text, int left, int baseline) => new(text, left, left + (text.Length * 20), baseline, 30);
        var text = LayoutText.Write(
        [
            Word("Description", 80, 100), Word("Amount", 900, 102),
            Word("Consulting", 80, 160), Word("services", 300, 158), Word("1250.00", 900, 160),
            Word("Total", 80, 300), Word("3100.00", 900, 300),
        ]);

        var lines = text.Split('\n');
        Assert.Equal("Description", lines[0][..11]);
        Assert.Equal(lines[0].IndexOf("Amount", StringComparison.Ordinal), lines[1].IndexOf("1250.00", StringComparison.Ordinal)); // the column lines up
        Assert.Contains("Consulting services", lines[1], StringComparison.Ordinal); // a near word is joined by one space
        Assert.Equal("", lines[2]); // a wide gap between lines is a blank line
        Assert.StartsWith("Total", lines[3], StringComparison.Ordinal);
        Assert.Equal("", LayoutText.Write([]));
        Assert.DoesNotContain("Consulting", Word("Consulting", 0, 0).ToString(), StringComparison.Ordinal);
    }

    private static OcrSummary Summary(bool low = false, int leftOut = 0, params OcrSkippedPage[] skipped) =>
        new(2, skipped, leftOut, 0.9, low ? 0.5 : 0.9, low, "eng", 100);

    [Fact]
    public void A_scanned_document_adds_review_issues_by_the_steps_choice()
    {
        Assert.Empty(ExtractFieldsStep.OcrIssues(null, null)); // a digital document

        Assert.Equal(["ocr_used"], ExtractFieldsStep.OcrIssues(Summary(), null).Select(i => i.Code)); // the default: always
        Assert.Equal(["ocr_used"], ExtractFieldsStep.OcrIssues(Summary(), ExtractFieldsStep.OcrReviewAlways).Select(i => i.Code));
        Assert.Empty(ExtractFieldsStep.OcrIssues(Summary(), ExtractFieldsStep.OcrReviewLowConfidence));
        Assert.Equal(["ocr_low_confidence"], ExtractFieldsStep.OcrIssues(Summary(low: true), ExtractFieldsStep.OcrReviewLowConfidence).Select(i => i.Code));

        var issues = ExtractFieldsStep.OcrIssues(Summary(false, 3, new OcrSkippedPage(4, PdfPageImage.TooLarge), new OcrSkippedPage(5, PdfPageImage.Unsupported)), ExtractFieldsStep.OcrReviewLowConfidence);
        Assert.Equal([PdfPageImage.TooLarge, PdfPageImage.Unsupported, "ocr_pages_left_out"], issues.Select(i => i.Code));
        Assert.Contains("Page 4", issues[0].Message, StringComparison.Ordinal);
        Assert.Contains("3 more", issues[2].Message, StringComparison.Ordinal);
        Assert.All(issues, i => Assert.Null(i.Field));
    }
}
