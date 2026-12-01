using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Verso.Rendering.PdfCombine;

/// <summary>
/// Reads the text layer of a PDF with PdfPig (Apache-2.0, ADR 0027), page by page up to the limit. A PDF that can't be opened (encrypted, damaged, not a PDF)
/// is <see cref="PdfText.Unreadable"/>; one whose pages hold no text (a scan) is <see cref="PdfText.NoText"/>. Nothing in the PDF is run: no scripts, forms
/// or links are followed; only the text operators are read.
/// </summary>
public sealed class PdfPigTextReader : IPdfTextReader
{
    public PdfText Read(byte[] pdf, int maxPages)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        try
        {
            using var document = PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = true });
            var pages = Math.Min(document.NumberOfPages, Math.Max(1, maxPages));
            var text = new StringBuilder();
            for (var number = 1; number <= pages; number++)
            {
                var page = ContentOrderTextExtractor.GetText(document.GetPage(number)).Trim();
                if (page.Length == 0)
                {
                    continue;
                }

                if (text.Length > 0)
                {
                    text.Append("\n\n");
                }

                text.Append(page);
            }

            return text.Length == 0 ? new PdfText(null, pages, PdfText.NoText) : new PdfText(text.ToString(), pages, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PdfText(null, 0, PdfText.Unreadable); // the exception's text may quote the file: not kept
        }
    }
}
