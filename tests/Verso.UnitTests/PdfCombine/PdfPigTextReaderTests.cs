using System.Globalization;
using System.Text;
using Verso.Rendering;
using Verso.Rendering.PdfCombine;

namespace Verso.UnitTests.PdfCombine;

/// <summary>The PDF text reader of the Extract fields step (PdfPig, ADR 0027): pages joined, the page limit kept, scans and broken files reported, never thrown.</summary>
public sealed class PdfPigTextReaderTests
{
    /// <summary>A minimal, valid PDF with one page per text (Helvetica, not embedded); a null text gives a page with no text operators (like a scan).</summary>
    private static byte[] Pdf(params string?[] pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "", // the page tree, filled in below
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        var kids = new List<int>();
        foreach (var text in pages)
        {
            var content = text is null ? "" : $"BT /F1 12 Tf 72 720 Td ({text}) Tj ET";
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
            var contentId = objects.Count;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentId} 0 R >>");
            kids.Add(objects.Count);
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>";

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private readonly PdfPigTextReader _reader = new();

    [Fact]
    public void Reads_the_text_of_every_page_joined_by_a_blank_line()
    {
        var result = _reader.Read(Pdf("Invoice number INV-1001", "Total due 1250.50"), maxPages: 50);

        Assert.Null(result.Problem);
        Assert.Equal(2, result.Pages);
        Assert.Contains("Invoice number INV-1001", result.Text, StringComparison.Ordinal);
        Assert.Contains("\n\nTotal due 1250.50", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Stops_at_the_page_limit()
    {
        var result = _reader.Read(Pdf("first page", "second page", "third page"), maxPages: 2);

        Assert.Equal(2, result.Pages);
        Assert.DoesNotContain("third", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pdf_without_text_is_no_text()
    {
        var result = _reader.Read(Pdf(null, null), maxPages: 50);

        Assert.Equal(PdfText.NoText, result.Problem);
        Assert.Null(result.Text);
    }

    [Fact]
    public void Something_that_is_not_a_pdf_is_unreadable_and_never_throws()
    {
        Assert.Equal(PdfText.Unreadable, _reader.Read(Encoding.ASCII.GetBytes("not a pdf at all"), maxPages: 50).Problem);
        Assert.Equal(PdfText.Unreadable, _reader.Read([], maxPages: 50).Problem);
    }

    [Fact]
    public void ToString_never_prints_the_text() =>
        Assert.DoesNotContain("INV-1001", _reader.Read(Pdf("INV-1001"), 50).ToString(), StringComparison.Ordinal);
}
