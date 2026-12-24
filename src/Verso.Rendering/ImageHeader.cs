using System.Buffers.Binary;

namespace Verso.Rendering;

/// <summary>
/// Reads a PNG's, JPEG's or TIFF's width and height from its header without decoding the picture (OCR, ADR 0068), so that an image built to exhaust
/// memory is refused before a decoder sees it. Only these three formats are recognised; a TIFF may hold several pages (ADR 0068 addendum 1).
/// </summary>
public static class ImageHeader
{
    /// <summary>An image wider or taller than this is refused.</summary>
    public const int MaxSide = 10_000;

    /// <summary>An image with more pixels than this is refused (about A4 at 1,200 DPI).</summary>
    public const long MaxPixels = 40_000_000;

    public const string Png = "png";
    public const string Jpeg = "jpeg";
    public const string Tiff = "tiff";

    /// <summary>A TIFF's pages are counted up to this many; the rest are not looked at.</summary>
    public const int MaxTiffPages = 1_000;

    /// <summary>The format and size (a TIFF's first page), or false when the bytes are not a PNG, JPEG or TIFF whose header gives a size.</summary>
    public static bool TryRead(ReadOnlySpan<byte> bytes, out string format, out int width, out int height)
    {
        format = "";
        width = height = 0;
        if (bytes.Length >= 24 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            && bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
            var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
            if (w is 0 or > int.MaxValue || h is 0 or > int.MaxValue)
            {
                return false;
            }

            (format, width, height) = (Png, (int)w, (int)h);
            return true;
        }

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            return TryReadJpeg(bytes, out format, out width, out height);
        }

        if (TiffPages(bytes) is [var first, ..] && first.Width > 0 && first.Height > 0)
        {
            (format, width, height) = (Tiff, first.Width, first.Height);
            return true;
        }

        return false;
    }

    /// <summary>
    /// The size of each page of a TIFF (ADR 0068 addendum 1), in file order, read from the page directories (IFDs) without decoding anything; a page whose
    /// directory gives no usable size is <c>(0, 0)</c>. Null when the bytes are not a classic TIFF (<c>II*\0</c> or <c>MM\0*</c>; BigTIFF is not supported) or
    /// its first directory can't be read. A directory outside the file, or one already seen (a loop), ends the list; at most <see cref="MaxTiffPages"/> pages.
    /// </summary>
    public static IReadOnlyList<ImageSize>? TiffPages(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8)
        {
            return null;
        }

        bool little;
        if (bytes[0] == (byte)'I' && bytes[1] == (byte)'I' && bytes[2] == 42 && bytes[3] == 0)
        {
            little = true;
        }
        else if (bytes[0] == (byte)'M' && bytes[1] == (byte)'M' && bytes[2] == 0 && bytes[3] == 42)
        {
            little = false;
        }
        else
        {
            return null;
        }

        var pages = new List<ImageSize>();
        var seen = new HashSet<long>();
        long at = U32(bytes.Slice(4, 4), little);
        while (at != 0 && pages.Count < MaxTiffPages)
        {
            if (at < 8 || at + 2 > bytes.Length || !seen.Add(at))
            {
                break;
            }

            var entries = U16(bytes.Slice((int)at, 2), little);
            var end = at + 2 + (12L * entries);
            if (end + 4 > bytes.Length)
            {
                break;
            }

            int width = 0, height = 0;
            for (var i = 0; i < entries; i++)
            {
                var entry = bytes.Slice((int)(at + 2 + (12 * i)), 12);
                var tag = U16(entry, little);
                if (tag is not (256 or 257) || U32(entry.Slice(4, 4), little) != 1)
                {
                    continue;
                }

                // ImageWidth (256) and ImageLength (257): one SHORT (type 3) or LONG (type 4), held in the entry itself.
                long value = U16(entry.Slice(2, 2), little) switch
                {
                    3 => U16(entry.Slice(8, 2), little),
                    4 => U32(entry.Slice(8, 4), little),
                    _ => 0,
                };
                var size = value is > 0 and <= int.MaxValue ? (int)value : 0;
                if (tag == 256)
                {
                    width = size;
                }
                else
                {
                    height = size;
                }
            }

            pages.Add(width > 0 && height > 0 ? new ImageSize(width, height) : default);
            at = U32(bytes.Slice((int)end, 4), little);
        }

        return pages.Count == 0 ? null : pages;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint U32(ReadOnlySpan<byte> bytes, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);

    /// <summary>True when a size is within <see cref="MaxSide"/> and <see cref="MaxPixels"/>.</summary>
    public static bool WithinLimits(long width, long height) => width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && width * height <= MaxPixels;

    /// <summary>Walks the JPEG's marker segments to the first start-of-frame (SOF0..SOF15 except DHT, JPG and DAC), which holds the size.</summary>
    private static bool TryReadJpeg(ReadOnlySpan<byte> bytes, out string format, out int width, out int height)
    {
        format = "";
        width = height = 0;
        var at = 2;
        while (at + 4 <= bytes.Length)
        {
            if (bytes[at] != 0xFF)
            {
                return false;
            }

            var marker = bytes[at + 1];
            if (marker == 0xFF)
            {
                at++; // fill byte
                continue;
            }

            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                at += 2; // markers without a length
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                return false; // end of image or start of scan before any frame header
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 2, 2));
            if (length < 2 || at + 2 + length > bytes.Length)
            {
                return false;
            }

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (length < 7)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 5, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 7, 2));
                if (width == 0 || height == 0)
                {
                    return false;
                }

                format = Jpeg;
                return true;
            }

            at += 2 + length;
        }

        return false;
    }
}

/// <summary>A picture's size in pixels; <c>(0, 0)</c> when its header gives none.</summary>
public readonly record struct ImageSize(int Width, int Height);
