using System.IO.Compression;
using System.Text;
using Verso.Rendering.Barcodes;

namespace Verso.Rendering.Docx;

/// <summary>A PNG of a barcode for a Word file (no SVG there). Written with the framework's zlib, no image library.</summary>
public static class BarcodePng
{
    /// <summary>The size in pixels: a QR code gets <paramref name="pixelsPerModule"/> each way, a linear code that wide and <paramref name="linearHeightPx"/> tall.</summary>
    public static byte[] Render(BarcodeSymbol symbol, string color, int pixelsPerModule = 4, int linearHeightPx = 120)
    {
        var q = symbol.QuietModules;
        var widthPx = (symbol.Width + (2 * q)) * pixelsPerModule;
        var heightPx = symbol.IsLinear ? linearHeightPx : (symbol.Height + (2 * q)) * pixelsPerModule;
        var fg = (R: Convert.ToByte(color.Substring(1, 2), 16), G: Convert.ToByte(color.Substring(3, 2), 16), B: Convert.ToByte(color.Substring(5, 2), 16));

        var raw = new byte[heightPx * ((widthPx * 3) + 1)];
        var offset = 0;
        for (var py = 0; py < heightPx; py++)
        {
            raw[offset++] = 0; // filter: none
            var row = symbol.IsLinear ? symbol.Rows[0] : RowAt(symbol, (py / pixelsPerModule) - q);
            for (var px = 0; px < widthPx; px++)
            {
                var mx = (px / pixelsPerModule) - q;
                var dark = row is not null && mx >= 0 && mx < row.Length && row[mx];
                raw[offset++] = dark ? fg.R : (byte)255;
                raw[offset++] = dark ? fg.G : (byte)255;
                raw[offset++] = dark ? fg.B : (byte)255;
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(raw);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteInt(header, 0, widthPx);
        WriteInt(header, 4, heightPx);
        header[8] = 8; // bit depth
        header[9] = 2; // colour type: RGB
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", compressed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static bool[]? RowAt(BarcodeSymbol symbol, int y) => y >= 0 && y < symbol.Height ? symbol.Rows[y] : null;

    private static void WriteInt(byte[] target, int at, int value)
    {
        target[at] = (byte)(value >> 24);
        target[at + 1] = (byte)(value >> 16);
        target[at + 2] = (byte)(value >> 8);
        target[at + 3] = (byte)value;
    }

    private static void Chunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteInt(length, 0, data.Length);
        stream.Write(length);
        var body = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type, body);
        data.CopyTo(body, 4);
        stream.Write(body);
        var crc = new byte[4];
        WriteInt(crc, 0, unchecked((int)Crc32(body)));
        stream.Write(crc);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static uint Crc32(byte[] bytes)
    {
        var c = 0xFFFFFFFF;
        foreach (var b in bytes)
        {
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        }

        return c ^ 0xFFFFFFFF;
    }
}
