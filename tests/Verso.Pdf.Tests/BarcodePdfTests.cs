using System.Text.Json;
using Microsoft.Playwright;
using Verso.Rendering;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using static Verso.Pdf.Tests.PdfTestSupport;

namespace Verso.Pdf.Tests;

/// <summary>Barcodes (ADR 0060) printed by real Chromium: inline SVG with JavaScript off and the network blocked.</summary>
[Collection("Chromium")]
public sealed class BarcodePdfTests(PrinterFixture fixture) : IClassFixture<PrinterFixture>
{
    private const string LayoutJson = """
        { "layoutSchemaVersion": 1,
          "header": { "heightMm": 30, "elements": [
            { "id": "hq", "type": "barcode", "xMm": 150, "yMm": 2, "widthMm": 26, "heightMm": 26, "props": { "format": "qr", "value": "https://example.org/pay?ref={{invoice.number}}" } } ] },
          "body": { "blocks": [
            { "id": "t", "type": "text", "props": { "text": "Invoice {{invoice.number}}" } },
            { "id": "b1", "type": "barcode", "spaceBeforeMm": 5, "props": { "format": "code128", "value": "{{invoice.number}}", "widthMm": 80, "heightMm": 20 } },
            { "id": "b2", "type": "barcode", "spaceBeforeMm": 5, "props": { "format": "ean13", "value": "400638133393", "widthMm": 50, "heightMm": 22 } },
            { "id": "b3", "type": "barcode", "spaceBeforeMm": 5, "props": { "format": "qr", "value": "{{invoice.number}}", "showText": true, "color": "#0A6E8A" } } ] } }
        """;

    private static RenderResult Render() =>
        HtmlRenderer.Render(ParseLayout(), A4, JsonDocument.Parse("""{ "invoice": { "number": "INV-2026-003901" } }""").RootElement.Clone(), RenderMode.Final, "Barcodes");

    private static TemplateLayout ParseLayout()
    {
        var (layout, errors) = LayoutParser.Parse(LayoutJson);
        Assert.True(layout is not null, string.Join("; ", errors.Select(e => e.Message)));
        return layout!;
    }

    [Fact]
    public async Task Pdf_PrintsTheBarcodes_AsVectorGraphics_OnOnePage()
    {
        var result = Render();
        Assert.Empty(result.Issues);

        var output = await fixture.Printer.PrintAsync(result.Print, CancellationToken.None);

        var pages = PageTexts(output.Content);
        Assert.Single(pages);
        Assert.Contains("INV-2026-003901", pages[0], StringComparison.Ordinal);
        Assert.Contains("4006381333931", pages[0], StringComparison.Ordinal); // EAN-13 with its check digit
        Assert.True(output.Content.Length > 3_000);
    }

    // For a manual decode check with an independent reader: VERSO_DUMP_BARCODES=<folder> writes a screenshot of the preview.
    [Fact]
    public async Task DumpPreviewScreenshot()
    {
        var dir = Environment.GetEnvironmentVariable("VERSO_DUMP_BARCODES");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync(new BrowserNewPageOptions { ViewportSize = new ViewportSize { Width = 1000, Height = 900 }, DeviceScaleFactor = 2 });
        await page.SetContentAsync(Render().Html);
        await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(dir, "preview.png"), FullPage = true });
    }
}
