using System.Buffers.Binary;
using Verso.Ocr;
using Verso.Rendering;

namespace Verso.UnitTests.Ocr;

/// <summary>
/// TIFF scans (ADR 0068 addendum 1): each page's size is read from its directory without decoding anything, so a page built to exhaust memory is refused
/// first, and the real engine reads a fax-style CCITT G4 page and every page of a multi-page TIFF.
/// </summary>
public sealed class TiffTests : IDisposable
{
    private readonly TesseractOcrReader _reader = new(new OcrOptions { TessdataPath = OcrFiles.Tessdata() });

    public void Dispose() => _reader.Dispose();

    /// <summary>
    /// A classic TIFF of page directories only (no picture data): each page gives ImageWidth (256) and ImageLength (257), SHORT when it fits, else LONG;
    /// a page of (0, 0) leaves both out. <paramref name="loop"/> points the last directory back at the first.
    /// </summary>
    private static byte[] Tiff(bool little, IReadOnlyList<(int Width, int Height)> pages, bool loop = false)
    {
        var bytes = new byte[8 + (pages.Count * (2 + (2 * 12) + 4))];
        void U16(int at, int value)
        {
            if (little) { BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), (ushort)value); } else { BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at), (ushort)value); }
        }

        void U32(int at, long value)
        {
            if (little) { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), (uint)value); } else { BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at), (uint)value); }
        }

        bytes[0] = bytes[1] = (byte)(little ? 'I' : 'M');
        U16(2, 42);
        U32(4, 8);
        var at = 8;
        for (var p = 0; p < pages.Count; p++)
        {
            var (width, height) = pages[p];
            var entries = width > 0 ? 2 : 0;
            U16(at, entries);
            var entry = at + 2;
            foreach (var (tag, value) in entries == 0 ? [] : new[] { (256, width), (257, height) })
            {
                U16(entry, tag);
                if (value <= ushort.MaxValue)
                {
                    U16(entry + 2, 3); // SHORT
                    U32(entry + 4, 1);
                    U16(entry + 8, value);
                }
                else
                {
                    U16(entry + 2, 4); // LONG
                    U32(entry + 4, 1);
                    U32(entry + 8, value);
                }

                entry += 12;
            }

            var next = at + 2 + (2 * 12) + 4;
            U32(at + 2 + (entries * 12), p < pages.Count - 1 ? next : loop ? 8 : 0);
            at = next;
        }

        return bytes;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Every_page_size_is_read_from_the_directories_in_either_byte_order(bool little)
    {
        var pages = ImageHeader.TiffPages(Tiff(little, [(2480, 3508), (100_000, 50), (0, 0)]));

        Assert.Equal([new ImageSize(2480, 3508), new ImageSize(100_000, 50), default], pages);
        Assert.True(ImageHeader.TryRead(Tiff(little, [(2480, 3508)]), out var format, out var width, out var height));
        Assert.Equal((ImageHeader.Tiff, 2480, 3508), (format, width, height));
    }

    [Fact]
    public void A_loop_a_directory_outside_the_file_bigtiff_and_other_bytes_are_handled_without_decoding()
    {
        Assert.Equal(2, ImageHeader.TiffPages(Tiff(true, [(10, 10), (20, 20)], loop: true))!.Count); // the loop ends the list

        var cut = Tiff(true, [(10, 10), (20, 20)]);
        Assert.Single(ImageHeader.TiffPages(cut.AsSpan(0, cut.Length - 20))!); // the second directory runs past the end

        var outside = Tiff(true, [(10, 10)]);
        BinaryPrimitives.WriteUInt32LittleEndian(outside.AsSpan(4), 1_000_000);
        Assert.Null(ImageHeader.TiffPages(outside));

        Assert.Null(ImageHeader.TiffPages([(byte)'I', (byte)'I', 43, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])); // BigTIFF
        Assert.Null(ImageHeader.TiffPages(OcrFiles.Fixture("invoice.png")));
        Assert.Null(ImageHeader.TiffPages([0x49, 0x49, 0x2A]));
        Assert.Equal(ImageHeader.MaxTiffPages, ImageHeader.TiffPages(Tiff(false, [.. Enumerable.Repeat((5, 5), ImageHeader.MaxTiffPages + 5)]))!.Count);
    }

    [Fact]
    public void The_fixtures_are_one_page_and_two_pages()
    {
        Assert.Equal([new ImageSize(1600, 1000)], ImageHeader.TiffPages(OcrFiles.Fixture("invoice-g4.tif")));
        Assert.Equal([new ImageSize(1600, 1000), new ImageSize(1000, 1600)], ImageHeader.TiffPages(OcrFiles.Fixture("invoice-2pages.tif")));
    }

    [Fact]
    public async Task A_fax_style_ccitt_g4_scan_is_read()
    {
        var page = await _reader.ReadAsync(OcrFiles.Fixture("invoice-g4.tif"), 0, CancellationToken.None);

        Assert.Null(page.Problem);
        Assert.True(page.MeanConfidence > 0.8, $"mean confidence {page.MeanConfidence}");
        var text = LayoutText.Write(page.Words);
        Assert.Contains("INV-2026-0042", text, StringComparison.Ordinal);
        Assert.Contains("3100.00", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_page_of_a_multi_page_tiff_is_read_and_a_page_it_does_not_have_is_unsupported()
    {
        var file = OcrFiles.Fixture("invoice-2pages.tif");

        var first = await _reader.ReadAsync(file, 0, CancellationToken.None);
        var second = await _reader.ReadAsync(file, 1, CancellationToken.None);

        Assert.Null(first.Problem);
        Assert.Contains("INV-2026-0042", LayoutText.Write(first.Words), StringComparison.Ordinal);
        Assert.Null(second.Problem);
        Assert.Contains("INV-2026-0042", LayoutText.Write(second.Words), StringComparison.Ordinal);
        Assert.Equal(OcrPage.Unsupported, (await _reader.ReadAsync(file, 2, CancellationToken.None)).Problem);
        Assert.Equal(OcrPage.Unsupported, (await _reader.ReadAsync(file, -1, CancellationToken.None)).Problem);
        Assert.Equal(OcrPage.Unsupported, (await _reader.ReadAsync(OcrFiles.Fixture("invoice.png"), 1, CancellationToken.None)).Problem); // one page only
    }

    [Fact]
    public async Task A_huge_or_sizeless_page_is_refused_before_decoding()
    {
        // Directories only, no picture data: decoding would fail, so TooLarge proves the size was checked first.
        var file = Tiff(true, [(20_000, 100), (0, 0), (8_000, 8_000)]);

        Assert.Equal(OcrPage.TooLarge, (await _reader.ReadAsync(file, 0, CancellationToken.None)).Problem);
        Assert.Equal(OcrPage.Unsupported, (await _reader.ReadAsync(file, 1, CancellationToken.None)).Problem);
        Assert.Equal(OcrPage.TooLarge, (await _reader.ReadAsync(file, 2, CancellationToken.None)).Problem); // 64 MP > 40 MP
    }
}
