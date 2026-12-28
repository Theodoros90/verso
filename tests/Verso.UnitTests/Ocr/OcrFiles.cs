using System.Globalization;
using System.IO.Compression;
using System.Text;
using Verso.Rendering;

namespace Verso.UnitTests.Ocr;

/// <summary>Synthetic inputs for the OCR tests (ADR 0068): the fixture pictures, the language data folder, and hand-built PDFs whose pages are pictures.</summary>
internal static class OcrFiles
{
    public static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "ocr", name));

    /// <summary>tools/ocr/tessdata (VERSO_TESSDATA overrides); the tests fail, never skip, when tools/ocr/install-tessdata.ps1 has not been run.</summary>
    public static string Tessdata()
    {
        var path = Environment.GetEnvironmentVariable("VERSO_TESSDATA");
        if (string.IsNullOrEmpty(path))
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Verso.slnx")))
            {
                dir = dir.Parent;
            }

            path = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repository root (Verso.slnx) not found."), "tools", "ocr", "tessdata");
        }

        Assert.True(File.Exists(Path.Combine(path, "eng.traineddata")) && File.Exists(Path.Combine(path, "osd.traineddata")),
            $"OCR language data missing in {path}: run powershell -ExecutionPolicy Bypass -File tools/ocr/install-tessdata.ps1");
        return path;
    }

    /// <summary>One page of a picture PDF, maybe with text over the picture: an image XObject with its filter, declared size and stored bytes, drawn over <paramref name="Coverage"/> of the page; or text.</summary>
    public sealed record PicturePage(string? Filter, int Width, int Height, byte[] Bytes, string ColorSpace = "/DeviceRGB", double Coverage = 1, string? Text = null, bool InvisibleText = false);

    public static PicturePage Jpeg(byte[] jpeg, double coverage = 1)
    {
        Assert.True(ImageHeader.TryRead(jpeg, out _, out var w, out var h));
        return new PicturePage("/DCTDecode", w, h, jpeg, Coverage: coverage);
    }

    /// <summary>A grey Flate-compressed picture of the given size (a white page with a dark band), decoded to PNG by PdfPig.</summary>
    public static PicturePage FlateGrey(int width, int height)
    {
        var raw = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                raw[(y * width) + x] = (byte)(y > height / 3 && y < height / 2 ? 0 : 255);
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(raw);
        }

        return new PicturePage("/FlateDecode", width, height, compressed.ToArray(), "/DeviceGray");
    }

    public static PicturePage TextPage(string text) => new(null, 0, 0, [], Text: text);

    /// <summary>A valid PDF (612 x 792 points per page) with one picture or one line of text per page; the stored bytes are written as they are.</summary>
    public static byte[] PicturePdf(params PicturePage[] pages)
    {
        var objects = new List<byte[]>
        {
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Array.Empty<byte>(), // the page tree, filled in below
            Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        };
        var kids = new List<int>();
        foreach (var page in pages)
        {
            string content;
            var resources = "/Font << /F1 3 0 R >>";
            if (page.Text is not null && page.Bytes.Length == 0)
            {
                content = $"BT /F1 12 Tf 72 720 Td ({page.Text}) Tj ET";
            }
            else
            {
                objects.Add([.. Ascii($"<< /Type /XObject /Subtype /Image /Width {page.Width} /Height {page.Height} /ColorSpace {page.ColorSpace} /BitsPerComponent 8 /Filter {page.Filter} /Length {page.Bytes.Length} >>\nstream\n"), .. page.Bytes, .. Ascii("\nendstream")]);
                resources += $" /XObject << /Im1 {objects.Count} 0 R >>";
                var side = Math.Sqrt(page.Coverage);
                content = string.Create(CultureInfo.InvariantCulture, $"q {612 * side:0.##} 0 0 {792 * side:0.##} 0 0 cm /Im1 Do Q");
                if (page.Text is not null)
                {
                    content += $" BT {(page.InvisibleText ? 3 : 0)} Tr /F1 12 Tf 72 720 Td ({page.Text}) Tj ET"; // 3: neither filled nor drawn, as scanners write their text layer
                }
            }

            objects.Add(Ascii($"<< /Length {content.Length} >>\nstream\n{content}\nendstream"));
            var contentId = objects.Count;
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << {resources} >> /Contents {contentId} 0 R >>"));
            kids.Add(objects.Count);
        }

        objects[1] = Ascii($"<< /Type /Pages /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>");

        using var pdf = new MemoryStream();
        pdf.Write(Ascii("%PDF-1.4\n"));
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Position);
            pdf.Write(Ascii($"{i + 1} 0 obj\n"));
            pdf.Write(objects[i]);
            pdf.Write(Ascii("\nendobj\n"));
        }

        var xref = pdf.Position;
        var tail = new StringBuilder();
        tail.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            tail.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        tail.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        pdf.Write(Ascii(tail.ToString()));
        return pdf.ToArray();
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
}
