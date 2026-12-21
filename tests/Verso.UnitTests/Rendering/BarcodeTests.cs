using Verso.Rendering;
using Verso.Rendering.Barcodes;
using Verso.Rendering.Docx;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using static Verso.UnitTests.Rendering.TestFiles;

namespace Verso.UnitTests.Rendering;

public sealed class BarcodeTests
{
    private static BarcodeSymbol Encode(BarcodeFormat format, string value, QrLevel level = QrLevel.M)
    {
        Assert.True(BarcodeEncoder.TryEncode(format, value, level, out var symbol, out var error), error);
        return symbol;
    }

    private static string Fail(BarcodeFormat format, string value)
    {
        Assert.False(BarcodeEncoder.TryEncode(format, value, QrLevel.M, out _, out var error));
        return error;
    }

    // ----- Symbology tables -----

    [Fact]
    public void Code128Table_EverySymbolIsElevenModulesAndDistinct()
    {
        var table = Linear.Code128Table;
        Assert.Equal(107, table.Count);
        for (var i = 0; i < 106; i++)
        {
            Assert.Equal(6, table[i].Length);
            Assert.Equal(11, table[i].Sum(c => c - '0'));
        }

        Assert.Equal(13, table[106].Sum(c => c - '0'));
        Assert.Equal(107, table.Distinct().Count());
    }

    [Fact]
    public void Code39AndItfTables_HaveTheRightNumberOfWideElements()
    {
        Assert.Equal(43, Linear.Code39Patterns.Length);
        Assert.All(Linear.Code39Patterns, p => Assert.Equal(3, p.Count(c => c == 'w')));
        Assert.Equal(3, Linear.Code39Start.Count(c => c == 'w'));
        Assert.Equal(43, Linear.Code39Patterns.Distinct().Count());
        Assert.All(Linear.ItfPatterns, p => Assert.Equal(2, p.Count(c => c == 'w')));
        Assert.Equal(10, Linear.ItfPatterns.Distinct().Count());
    }

    // ----- Linear codes -----

    [Fact]
    public void Code128_TextUsesStartBCheckDigitAndStop()
    {
        var symbol = Encode(BarcodeFormat.Code128, "A");

        // start B + "A" + check + stop = 11 + 11 + 11 + 13 modules
        Assert.Equal(46, symbol.Width);
        Assert.True(symbol.IsLinear);
        Assert.Equal("A", symbol.HumanText);
        // start B is 211214: bar 2, space 1, bar 1, space 2, bar 1, space 4
        Assert.Equal("11010010000", string.Concat(symbol.Rows[0].Take(11).Select(b => b ? '1' : '0')));
    }

    [Fact]
    public void Code128_LongDigitRunsSwitchToCodeC()
    {
        // "123456": start C + 3 pairs + check + stop = 6 symbols of 11 + 13 modules
        Assert.Equal((5 * 11) + 13, Encode(BarcodeFormat.Code128, "123456").Width);
        // "12345": start B, "1", switch to C, "23", "45", check, stop = 6 symbols of 11 + 13
        Assert.Equal((6 * 11) + 13, Encode(BarcodeFormat.Code128, "12345").Width);
        // "AB1234": start B, A, B, switch C, 12, 34, check, stop = 7 symbols + 13
        Assert.Equal((7 * 11) + 13, Encode(BarcodeFormat.Code128, "AB1234").Width);
    }

    [Theory]
    [InlineData("é")]
    [InlineData("tab\there")]
    public void Code128_RefusesWhatItCannotCarry(string value) => Assert.Contains("ASCII", Fail(BarcodeFormat.Code128, value));

    [Fact]
    public void Code39_StartsAndEndsWithStar_AndRefusesLowerCase()
    {
        var symbol = Encode(BarcodeFormat.Code39, "AB-1");

        // 6 characters (* A B - 1 *) of 3 wide + 6 narrow elements = 15 modules, plus 5 gaps
        Assert.Equal((6 * 15) + 5, symbol.Width);
        Assert.Contains("lower-case", Fail(BarcodeFormat.Code39, "ab"));
    }

    [Fact]
    public void Ean13_AddsAndVerifiesTheCheckDigit()
    {
        Assert.Equal(1, Linear.EanCheckDigit("400638133393"));
        var withCheck = Encode(BarcodeFormat.Ean13, "4006381333931");
        var computed = Encode(BarcodeFormat.Ean13, "400638133393");

        Assert.Equal(95, withCheck.Width);
        Assert.Equal("4006381333931", computed.HumanText);
        Assert.Equal(withCheck.Rows[0], computed.Rows[0]);
        Assert.Contains("should be 1", Fail(BarcodeFormat.Ean13, "4006381333932"));
        Assert.Contains("12 digits", Fail(BarcodeFormat.Ean13, "12345"));
        Assert.Contains("12 digits", Fail(BarcodeFormat.Ean13, "40063813339A"));
    }

    [Fact]
    public void Itf_NeedsAnEvenNumberOfDigits()
    {
        var symbol = Encode(BarcodeFormat.Itf, "1234");

        // start 4 + 2 pairs of (2 wide + 3 narrow) x 2 = 14 modules each + stop 5
        Assert.Equal(4 + (2 * 18) + 5, symbol.Width);
        Assert.Contains("even", Fail(BarcodeFormat.Itf, "123"));
        Assert.Contains("digits only", Fail(BarcodeFormat.Itf, "12A4"));
    }

    // ----- QR -----

    [Fact]
    public void Qr_FormatAndVersionInformationMatchTheStandard()
    {
        // ISO/IEC 18004 Annex C: level M with mask 0, and version 7.
        Assert.Equal(0b101010000010010, QrCode.FormatInfo((int)QrLevel.M, 0));
        Assert.Equal(0b000111110010010100, QrCode.VersionInfo(7));
    }

    [Fact]
    public void Qr_ReedSolomonCodewordsHaveZeroSyndromes()
    {
        var data = Enumerable.Range(1, 40).Select(i => (byte)(i * 7)).ToArray();
        var divisor = QrCode.ReedSolomonDivisor(16);
        var ecc = QrCode.ReedSolomonRemainder(data, divisor);
        var word = data.Concat(ecc).ToArray();

        var alpha = 1;
        for (var i = 0; i < 16; i++)
        {
            var sum = 0;
            foreach (var b in word)
            {
                sum = QrCode.Multiply(sum, alpha) ^ b; // Horner at alpha^i
            }

            Assert.Equal(0, sum);
            alpha = QrCode.Multiply(alpha, 2);
        }
    }

    [Theory]
    [InlineData("hello", 21)]
    [InlineData("https://example.org/pay?ref=INV-2026-003901&amount=5516.69", 33)]
    public void Qr_PicksTheSmallestVersion(string value, int size)
    {
        var symbol = Encode(BarcodeFormat.Qr, value);

        Assert.False(symbol.IsLinear);
        Assert.Equal(size, symbol.Width);
        Assert.Equal(size, symbol.Height);
    }

    [Fact]
    public void Qr_HasFinderPatternsInThreeCorners_AndGrowsForLongValues()
    {
        var symbol = Encode(BarcodeFormat.Qr, "Verso");
        var n = symbol.Width;
        foreach (var (ox, oy) in new[] { (0, 0), (n - 7, 0), (0, n - 7) })
        {
            for (var d = 0; d < 7; d++)
            {
                Assert.True(symbol.Rows[oy][ox + d] && symbol.Rows[oy + 6][ox + d] && symbol.Rows[oy + d][ox] && symbol.Rows[oy + d][ox + 6]);
            }

            Assert.True(symbol.Rows[oy + 3][ox + 3]);
            Assert.False(symbol.Rows[oy + 1][ox + 1]);
        }

        Assert.True(Encode(BarcodeFormat.Qr, new string('x', 400), QrLevel.H).Width >= 69);
        Assert.False(BarcodeEncoder.TryEncode(BarcodeFormat.Qr, new string('€', 450), QrLevel.H, out _, out var tooLong));
        Assert.Contains("too long", tooLong);
    }

    // ----- Drawing -----

    [Fact]
    public void Svg_IsMadeOfNumbersAndAValidatedColour()
    {
        var svg = BarcodeSvg.Render(Encode(BarcodeFormat.Code128, "A"), "#112233", "code128 barcode: A");

        Assert.StartsWith("<svg ", svg);
        Assert.Contains("fill=\"#112233\"", svg);
        Assert.Contains("preserveAspectRatio=\"none\"", svg);
        Assert.DoesNotContain("<script", svg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Png_IsAWellFormedImageOfTheExpectedSize()
    {
        var symbol = Encode(BarcodeFormat.Qr, "hello");
        var png = BarcodePng.Render(symbol, "#000000", pixelsPerModule: 3);

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        var size = (21 + 8) * 3;
        Assert.Equal(size, (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19]);
        Assert.Equal(size, (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);
    }

    // ----- Layout, HTML and Word -----

    private const string Data = """{ "invoice": { "number": "INV-2026-003901", "iban": "CY17002001280000001200527600" }, "bad": { "n": "abc" }, "list": [1] }""";

    private static TemplateLayout Body(string props, string type = "barcode") =>
        ParseValid($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "b1", "type": "{{type}}", "props": {{props}} } ] } }""");

    [Fact]
    public void Parser_ReadsTheElement_AndAppliesDefaults()
    {
        var linear = Assert.IsType<BarcodeElement>(Body("""{ "format": "code128", "value": "{{invoice.number}}" }""").Body.Blocks[0].Element);
        var qr = Assert.IsType<BarcodeElement>(Body("""{ "format": "qr", "value": "x", "level": "q", "color": "#0A6E8A", "widthMm": 30, "heightMm": 30 }""").Body.Blocks[0].Element);

        Assert.True(linear.ShowText);
        Assert.Equal("#000000", linear.Color);
        Assert.False(qr.ShowText);
        Assert.Equal(QrLevel.Q, qr.Level);
        Assert.Equal(30, qr.BodyWidthMm);
    }

    [Theory]
    [InlineData("""{ "format": "pdf417", "value": "x" }""", "body.blocks[0].props.format")]
    [InlineData("""{ "value": "x" }""", "body.blocks[0].props.format")]
    [InlineData("""{ "format": "qr" }""", "body.blocks[0].props.value")]
    [InlineData("""{ "format": "qr", "value": "x", "color": "red" }""", "body.blocks[0].props.color")]
    [InlineData("""{ "format": "qr", "value": "x", "heightMm": 500 }""", "body.blocks[0].props.heightMm")]
    [InlineData("""{ "format": "qr", "value": "x", "level": "Z" }""", "body.blocks[0].props.level")]
    [InlineData("""{ "format": "qr", "value": "x", "extra": 1 }""", "body.blocks[0].props.extra")]
    public void Parser_RejectsBadProps(string props, string errorPath)
    {
        var (layout, errors) = LayoutParser.Parse($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "b1", "type": "barcode", "props": {{props}} } ] } }""");

        Assert.Null(layout);
        Assert.Contains(errors, e => e.Path == errorPath);
    }

    [Fact]
    public void Html_RendersAnSvgWithTheValueFilledIn()
    {
        var layout = Body("""{ "format": "code128", "value": "{{invoice.number}}", "widthMm": 70, "heightMm": 18 }""");
        var ctx = new RenderContext(RenderMode.Final);

        var html = HtmlRenderer.RenderBlock(layout.Body.Blocks[0], Json(Data), ctx);

        Assert.Empty(ctx.Issues);
        Assert.Contains("<svg ", html);
        Assert.Contains("width:70mm;height:18mm", html);
        Assert.Contains("<div class=\"v-bc-text\">INV-2026-003901</div>", html);
    }

    [Fact]
    public void Html_InAHeader_FillsTheElementBox()
    {
        var layout = ParseValid("""{ "layoutSchemaVersion": 1, "header": { "heightMm": 30, "elements": [ { "id": "b1", "type": "barcode", "xMm": 100, "yMm": 2, "widthMm": 25, "heightMm": 25, "props": { "format": "qr", "value": "{{invoice.iban}}" } } ] } }""");

        var result = HtmlRenderer.Render(layout, A4, Json(Data), RenderMode.Final, "t");

        Assert.Empty(result.Issues);
        Assert.Contains("left:100mm;top:2mm;width:25mm;height:25mm", result.Html);
        Assert.Contains("<svg ", result.Print.HeaderTemplate);
        Assert.DoesNotContain("class=\"v-bc-text\"", result.Html);
    }

    [Theory]
    [InlineData("""{ "format": "ean13", "value": "{{invoice.number}}" }""", "barcode.invalid_value")]
    [InlineData("""{ "format": "qr", "value": "{{invoice.missing}}" }""", "binding.missing")]
    [InlineData("""{ "format": "qr", "value": "{{list}}" }""", "binding.not_scalar")]
    [InlineData("""{ "format": "code39", "value": "{{bad.n}}" }""", "barcode.invalid_value")]
    [InlineData("""{ "format": "qr", "value": "{{" }""", null)]
    public void BadValue_IsReported_AndNeverEncodedAsSomethingElse(string props, string? code)
    {
        var layout = Body(props);
        var ctx = new RenderContext(RenderMode.Final);

        var html = HtmlRenderer.RenderBlock(layout.Body.Blocks[0], Json(Data), ctx);

        if (code is null)
        {
            return; // a lone "{{" is literal text
        }

        Assert.Contains(ctx.Issues, i => i.Code == code && i.Severity == IssueSeverity.Error);
        Assert.Contains("v-bc-bad", html);
        Assert.DoesNotContain("<svg", html);
        Assert.DoesNotContain("INV-2026", string.Concat(ctx.Issues.Select(i => i.Message))); // no values in messages
    }

    [Fact]
    public void Docx_GetsAPictureWithTheValueAsCaption()
    {
        var layout = Body("""{ "format": "code128", "value": "{{invoice.number}}" }""");

        var resolved = DocumentResolver.Resolve(layout, A4, Json(Data), "t");

        Assert.Empty(resolved.Issues);
        var block = Assert.IsType<BarcodeBlock>(Assert.Single(resolved.Body));
        Assert.Equal("INV-2026-003901", block.Caption);
        Assert.Equal(60, block.WidthMm);
        var bytes = new DocxWriter().Write(resolved, DocxProtection.AllowEdits);
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(bytes), false);
        Assert.Single(doc.MainDocumentPart!.ImageParts);
        Assert.Contains("INV-2026-003901", doc.MainDocumentPart.Document!.InnerText);
    }

    [Fact]
    public void Docx_LeavesOutAnUnencodableBarcode_AndReportsIt()
    {
        var layout = Body("""{ "format": "ean13", "value": "{{invoice.number}}" }""");

        var resolved = DocumentResolver.Resolve(layout, A4, Json(Data), "t");

        Assert.Empty(resolved.Body);
        Assert.Contains(resolved.Issues, i => i.Code == "barcode.invalid_value");
    }

    // Writes the symbols as PNG files for a decode check with an independent reader (see docs/adr/0060-barcodes.md).
    [Fact]
    public void DumpForExternalDecoding()
    {
        var dir = Environment.GetEnvironmentVariable("VERSO_DUMP_BARCODES");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        var cases = new (BarcodeFormat Format, string Value, QrLevel Level)[]
        {
            (BarcodeFormat.Code128, "INV-2026-003901", QrLevel.M), (BarcodeFormat.Code128, "1234567890", QrLevel.M), (BarcodeFormat.Code128, "12345", QrLevel.M),
            (BarcodeFormat.Code128, "AB1234cd5678", QrLevel.M), (BarcodeFormat.Code128, "Hello, World! ~", QrLevel.M),
            (BarcodeFormat.Code39, "INV-2026 003901", QrLevel.M), (BarcodeFormat.Ean13, "400638133393", QrLevel.M), (BarcodeFormat.Ean13, "9780201379624", QrLevel.M),
            (BarcodeFormat.Itf, "00123456789012", QrLevel.M), (BarcodeFormat.Itf, "123456", QrLevel.M),
            (BarcodeFormat.Qr, "hello", QrLevel.L), (BarcodeFormat.Qr, "hello", QrLevel.M), (BarcodeFormat.Qr, "hello", QrLevel.Q), (BarcodeFormat.Qr, "hello", QrLevel.H),
            (BarcodeFormat.Qr, "https://example.org/pay?ref=INV-2026-003901&amount=5516.69", QrLevel.M),
            (BarcodeFormat.Qr, "Zażółć gęślą jaźń – €", QrLevel.M), (BarcodeFormat.Qr, new string('a', 150) + "0123456789", QrLevel.M),
            (BarcodeFormat.Qr, string.Concat(Enumerable.Range(0, 40).Select(i => "block" + i + ";")), QrLevel.Q),
            (BarcodeFormat.Qr, string.Concat(Enumerable.Range(0, 70).Select(i => "row" + i + ";")), QrLevel.H),
        };
        var index = 0;
        foreach (var (format, value, level) in cases)
        {
            var symbol = Encode(format, value, level);
            var name = $"{index++:00}-{BarcodeEncoder.Name(format)}-{level}";
            File.WriteAllBytes(Path.Combine(dir, name + ".png"), BarcodePng.Render(symbol, "#000000", pixelsPerModule: 4, linearHeightPx: 100));
            File.WriteAllText(Path.Combine(dir, name + ".txt"), symbol.HumanText);
        }
    }
}
