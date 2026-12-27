using System.Text.Json;
using Verso.Rendering;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using Verso.Rendering.PdfCombine;
using static Verso.Pdf.Tests.PdfTestSupport;

namespace Verso.Pdf.Tests;

/// <summary>Seal PDF (ADR 0085) on PDFs as Verso really makes them: printed by Chromium, and two of those combined.</summary>
[Collection("Chromium")]
public sealed class SealedPdfTests(PrinterFixture fixture) : IClassFixture<PrinterFixture>
{
    [Fact]
    public async Task Printed_and_combined_pdfs_can_be_sealed_and_keep_their_text()
    {
        var (layout, _) = LayoutParser.Parse("""
            { "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "t", "type": "text", "props": { "text": "Invoice {{invoice.number}}" } } ] } }
            """);
        var html = HtmlRenderer.Render(layout!, A4, JsonDocument.Parse("""{ "invoice": { "number": "INV-2026-003901" } }""").RootElement.Clone(), RenderMode.Final, "Sealed");
        var printed = (await fixture.Printer.PrintAsync(html.Print, CancellationToken.None)).Content;
        var combined = new PdfSharpCombiner().Combine([new PdfPart("a", printed), new PdfPart("b", printed)], bookmarks: true).Content;

        foreach (var (pdf, pages) in new[] { (printed, 1), (combined, 2) })
        {
            byte[]? signed = null;
            var result = await new PdfSharpSealer().SealAsync(pdf, "Issued by the bank", 24_000, (content, _) => { signed = content; return Task.FromResult<byte[]>([1, 2, 3]); }, CancellationToken.None);

            Assert.Equal(signed, new PdfSharpSealer().Read(result).Content);
            var texts = PageTexts(result);
            Assert.Equal(pages, texts.Count);
            Assert.All(texts, t => Assert.Contains("INV-2026-003901", t, StringComparison.Ordinal));
        }
    }
}
