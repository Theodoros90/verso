using System.Buffers.Binary;

namespace Verso.Rendering;

/// <summary>
/// Reads a PNG's or JPEG's width and height from its header without decoding the picture (OCR, ADR 0068), so that an image built to exhaust memory is refused
/// before a decoder sees it. Only these two formats are recognised.
/// </summary>
public static class ImageHeader
{
    /// <summary>An image wider or taller than this is refused.</summary>
    public const int MaxSide = 10_000;

    /// <summary>An image with more pixels than this is refused (about A4 at 1,200 DPI).</summary>
    public const long MaxPixels = 40_000_000;

    public const string Png = "png";
    public const string Jpeg = "jpeg";

    /// <summary>The format and size, or false when the bytes are not a PNG or JPEG whose header gives a size.</summary>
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

        return false;
    }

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
