using Verso.Rendering;
using Verso.Rendering.PdfCombine;

namespace Verso.UnitTests.Ocr;

/// <summary>
/// The PDF reader's scanned pages (ADR 0068): a page without text whose largest picture covers at least half of it gives that picture (JPEG as stored, other
/// filters decoded to PNG by PdfPig); JBIG2 and JPEG 2000 are unsupported, a picture over the size limit is refused before decoding, a small picture is not a
/// scan, the page limit counts what is left out, and without being asked the reader takes no pictures at all.
/// </summary>
public sealed class ScannedPdfPagesTests
{
    private readonly PdfPigTextReader _reader = new();

    [Fact]
    public void A_jpeg_page_is_handed_over_as_stored_and_a_flate_page_as_png()
    {
        var jpeg = OcrFiles.Fixture("invoice.jpg");
        var read = _reader.Read(OcrFiles.PicturePdf(OcrFiles.Jpeg(jpeg), OcrFiles.FlateGrey(300, 200)), 50, 20);

        Assert.Null(read.Problem);
        Assert.Null(read.Text);
        Assert.Equal(2, read.ImagePages.Count);
        Assert.Equal(jpeg, read.ImagePages[0].Image);
        Assert.True(ImageHeader.TryRead(read.ImagePages[1].Image, out var format, out var width, out var height));
        Assert.Equal((ImageHeader.Png, 300, 200), (format, width, height));
        Assert.DoesNotContain("255", read.ImagePages[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Jbig2_and_oversized_pictures_are_reported_and_a_small_picture_is_not_a_scan()
    {
        var read = _reader.Read(OcrFiles.PicturePdf(
            new OcrFiles.PicturePage("/JBIG2Decode", 100, 100, [1, 2, 3, 4], "/DeviceGray"),
            new OcrFiles.PicturePage("/FlateDecode", 20_000, 20_000, [1, 2, 3, 4], "/DeviceGray"),
            OcrFiles.FlateGrey(100, 100) with { Coverage = 0.1 }), 50, 20);

        Assert.Equal([(1, PdfPageImage.Unsupported), (2, PdfPageImage.TooLarge)], read.ImagePages.Select(p => (p.Page, p.Problem!)));
        Assert.All(read.ImagePages, p => Assert.Null(p.Image));
        Assert.Equal(3, read.PageTexts.Count);
    }

    [Fact]
    public void Pages_beyond_the_image_page_limit_are_counted_and_without_the_limit_nothing_changes()
    {
        var pdf = OcrFiles.PicturePdf(OcrFiles.FlateGrey(50, 50), OcrFiles.FlateGrey(50, 50), OcrFiles.FlateGrey(50, 50));

        var limited = _reader.Read(pdf, 50, 2);
        Assert.Equal([1, 2], limited.ImagePages.Select(p => p.Page));
        Assert.Equal(1, limited.ImagePagesLeftOut);

        var plain = _reader.Read(pdf, 50); // as before OCR: no pictures, a scan has no text
        Assert.Equal(PdfText.NoText, plain.Problem);
        Assert.Empty(plain.ImagePages);
        Assert.Empty(plain.PageTexts);
    }

    [Fact]
    public void With_pictures_a_page_that_has_text_gives_its_picture_too_and_tells_a_scanners_layer_from_visible_text()
    {
        var pdf = OcrFiles.PicturePdf(
            OcrFiles.TextPage("Cover letter"),
            OcrFiles.FlateGrey(50, 50) with { Text = "Scanner layer", InvisibleText = true },
            OcrFiles.FlateGrey(50, 50) with { Text = "Printed over a background" },
            OcrFiles.FlateGrey(50, 50),
            OcrFiles.FlateGrey(50, 50) with { Coverage = 0.1, Text = "A logo" });

        var read = _reader.ReadWithPictures(pdf, 50, 5);
        Assert.Equal([(2, false), (3, true), (4, false)], read.ImagePages.Select(p => (p.Page, p.HasVisibleText)));
        Assert.All(read.ImagePages, p => Assert.NotNull(p.Image));
        Assert.Contains("Scanner layer", read.PageTexts[1], StringComparison.Ordinal);

        var limited = _reader.ReadWithPictures(pdf, 50, 2);
        Assert.Equal([2, 3], limited.ImagePages.Select(p => p.Page));
        Assert.Equal(1, limited.ImagePagesLeftOut);

        // The ordinary reading is as before ADR 0090: a page with text is a digital page.
        Assert.Equal([4], _reader.Read(pdf, 50, 5).ImagePages.Select(p => p.Page));
    }
}
