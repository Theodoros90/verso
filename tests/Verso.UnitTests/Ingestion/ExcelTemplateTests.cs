using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Verso.Application.Ingestion;
using Verso.Rendering.Binding;

namespace Verso.UnitTests.Ingestion;

/// <summary>
/// Excel templates (ADR 0078): what an upload may contain, and what a filled workbook looks like. Filled workbooks are read back with Verso's own reader and
/// checked by the Open XML SDK's validator. No workbook saved by Excel itself was tried.
/// </summary>
public sealed class ExcelTemplateTests
{
    private const string Sheet1 = "xl/worksheets/sheet1.xml";
    private const string Sheet2 = "xl/worksheets/sheet2.xml";
    private const string Strings = "xl/sharedStrings.xml";
    private const string WorkbookPart = "xl/workbook.xml";
    private const string ChartPart = "xl/charts/chart1.xml";
    private const string SecondRow = "</row><row r=\"2\"><c r=\"A2\" t=\"inlineStr\"><is><t>{{account.fees[].name | upper}}</t></is></c><c r=\"B2\" t=\"inlineStr\"><is><t>{{account.fees[].fee|text}}</t></is></c></row></sheetData>";
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement ThreeLines => Data("""
        { "customer": { "name": "Halcyon & Sons <Ltd>" }, "lines": [
            { "date": "2026-11-02", "description": "Opening", "amount": 10.5 },
            { "date": "2026-11-03", "description": "=1+1", "amount": 200 },
            { "date": null, "amount": -3 } ] }
        """);

    private static ExcelTemplateResult Fill(ExcelTemplateSample template, JsonElement data)
    {
        var bytes = template.ToBytes();
        Assert.Empty(ExcelTemplate.Inspect(bytes).Problems);
        return ExcelTemplate.Fill(bytes, data, FormatOptions.Default)!;
    }

    private static string Part(byte[] workbook, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(workbook), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static List<string> Names(byte[] workbook)
    {
        using var zip = new ZipArchive(new MemoryStream(workbook), ZipArchiveMode.Read);
        return [.. zip.Entries.Select(e => e.FullName)];
    }

    private static string Csv(byte[] workbook)
    {
        var (csv, problem) = ExcelWorkbook.ToCsv(workbook);
        Assert.Null(problem);
        return csv!;
    }

    private static void AssertValid(byte[] workbook)
    {
        using var stream = new MemoryStream(workbook);
        using var document = SpreadsheetDocument.Open(stream, isEditable: false);
        var errors = new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(document).Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}").ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    private static string Problems(ExcelTemplateSample template) => string.Join("\n", ExcelTemplate.Inspect(template.ToBytes()).Problems);

    private static List<(string Code, string Message)> Issues(ExcelTemplateResult result) =>
        [.. result.Issues.Select(i => JsonSerializer.SerializeToElement(i)).Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("message").GetString()!))];

    private static ExcelTemplateSample Formula(string formula) => new ExcelTemplateSample().With(Sheet2, "COUNTA(Statement!B:B)-1", formula);

    // Filling ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSample_IsAccepted_AndSaysWhatIsInIt()
    {
        var template = new ExcelTemplateSample().ToBytes();
        AssertValid(template); // the fixture itself is a valid workbook

        var check = ExcelTemplate.Inspect(template);

        Assert.Empty(check.Problems);
        Assert.Equal(["Statement", "Summary"], check.Sheets.Select(s => s.Name));
        Assert.Equal("lines", check.Sheets[0].List);
        Assert.True(check.Sheets[0].HasNotes);
        Assert.False(check.Sheets[0].Hidden);
        Assert.Equal(["customer.name", "lines[].date", "lines[].description", "lines[].amount"], check.Sheets[0].Placeholders);
        Assert.Null(check.Sheets[1].List);
    }

    [Fact]
    public void ARowPerItem_KeepsTypesStylesAndHeight_AndTextIsNeverAFormula()
    {
        var result = Fill(new ExcelTemplateSample(), ThreeLines);

        Assert.Empty(result.Issues);
        Assert.Equal([new ExcelSheetRows("Statement", 3)], result.Rows);
        AssertValid(result.Content!);
        Assert.Equal(
            "Statement for Halcyon & Sons <Ltd>,,,\r\nTotal,,,\r\nDate,Description,Amount,Net\r\n2026-11-02,Opening,10.5,\r\n2026-11-03,=1+1,200,\r\n,,-3,\r\n",
            Csv(result.Content!));

        var rows = XDocument.Parse(Part(result.Content!, Sheet1)).Descendants(Main + "row").Where(r => (int)r.Attribute("r")! >= 6).ToList();
        Assert.Equal([6, 7, 8], rows.Select(r => (int)r.Attribute("r")!));
        Assert.All(rows, r => Assert.Equal("18", (string?)r.Attribute("ht")));
        Assert.Equal(["A7", "B7", "C7", "D7"], rows[1].Elements(Main + "c").Select(c => (string?)c.Attribute("r")));
        Assert.Equal(["1", null, "2", "2"], rows[1].Elements(Main + "c").Select(c => (string?)c.Attribute("s")));
        Assert.Equal("inlineStr", (string?)rows[1].Elements(Main + "c").ElementAt(1).Attribute("t"));
        Assert.All(rows, r => Assert.Equal("Lines[[#This Row],[Amount]]*0.81", r.Descendants(Main + "f").Single().Value));
    }

    [Fact]
    public void WhatEndsAtTheRow_EndsAtTheLastItem()
    {
        var content = Fill(new ExcelTemplateSample(), ThreeLines).Content!;

        var table = XDocument.Parse(Part(content, "xl/tables/table1.xml")).Root!;
        Assert.Equal("A5:D8", (string?)table.Attribute("ref"));
        Assert.Equal("A5:D8", (string?)table.Element(Main + "autoFilter")!.Attribute("ref"));
        var chart = Part(content, ChartPart);
        Assert.Contains("<c:f>Statement!$C$6:$C$8</c:f>", chart, StringComparison.Ordinal);
        Assert.Contains("<c:f>Statement!$B$6:$B$8</c:f>", chart, StringComparison.Ordinal);
        Assert.Contains("<c:f>Statement!$C$5</c:f>", chart, StringComparison.Ordinal);
        var workbook = Part(content, WorkbookPart);
        Assert.Contains("Statement!$C$6:$C$8<", workbook, StringComparison.Ordinal);
        Assert.Contains("Statement!$A$1:$D$8<", workbook, StringComparison.Ordinal);
        Assert.Contains("Statement!$5:$5<", workbook, StringComparison.Ordinal);
        var sheet = Part(content, Sheet1);
        Assert.Contains("<conditionalFormatting sqref=\"C6:C8\">", sheet, StringComparison.Ordinal);
        Assert.Contains("sqref=\"C6:C8\"><formula1>", sheet, StringComparison.Ordinal);
        Assert.Contains("<dimension ref=\"A1:D8\"", sheet, StringComparison.Ordinal);
        Assert.Contains("<f>SUM(Lines[Amount])</f>", sheet, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingOfTheTemplateItself_IsLeft_AndExcelIsAskedToCalculate()
    {
        var content = Fill(new ExcelTemplateSample(), ThreeLines).Content!;

        var names = Names(content);
        Assert.DoesNotContain(names, n => n.StartsWith("docProps/", StringComparison.Ordinal) || n.Contains("printerSettings", StringComparison.Ordinal) || n.Contains("calcChain", StringComparison.Ordinal));
        var all = string.Join("\n", names.Select(n => Part(content, n)));
        foreach (var gone in new[] { "Template Author", "Note Writer", "HQ-PRINTER", "999.5", "777.25", "12345", "{{", "printerSettings", "calcChain", "manual" })
        {
            Assert.DoesNotContain(gone, all, StringComparison.Ordinal);
        }

        Assert.Contains("fullCalcOnLoad=\"1\"", Part(content, WorkbookPart), StringComparison.Ordinal);
        Assert.Contains("Kept for the reader", all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "customer": { "name": "A" }, "lines": [] }""", 0)]
    [InlineData("""{ "customer": { "name": "A" }, "lines": [ { } ] }""", 1)]
    public void AnEmptyList_LeavesOneBlankRow(string json, int rows)
    {
        var result = Fill(new ExcelTemplateSample(), Data(json));

        Assert.Equal(rows, Assert.Single(result.Rows).Rows);
        AssertValid(result.Content!);
        Assert.Equal("Statement for A,,,\r\nTotal,,,\r\nDate,Description,Amount,Net\r\n", Csv(result.Content!));
        Assert.Contains("ref=\"A5:D6\"", Part(result.Content!, "xl/tables/table1.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void EachSheet_CanHaveItsOwnList()
    {
        var template = new ExcelTemplateSample().With(Sheet2, "</row></sheetData>", SecondRow).With("xl/drawings/drawing1.xml", "<xdr:row>9</xdr:row>", "<xdr:row>0</xdr:row>");

        var result = Fill(template, Data("""
            { "customer": { "name": "A" }, "lines": [ { "amount": 1 }, { "amount": 2 } ],
              "account": { "fees": [ { "name": "card", "fee": 1.50 }, { "name": "wire", "fee": 2 }, { "name": "post", "fee": 3 } ] } }
            """));

        Assert.Equal([new ExcelSheetRows("Statement", 2), new ExcelSheetRows("Summary", 3)], result.Rows);
        AssertValid(result.Content!);
        var sheet = Part(result.Content!, Sheet2);
        Assert.Contains("CARD", sheet, StringComparison.Ordinal);
        Assert.Contains("r=\"B4\" t=\"inlineStr\"", sheet, StringComparison.Ordinal);
        Assert.Contains("1.50", sheet, StringComparison.Ordinal);
    }

    [Fact]
    public void TextWithAPlaceholder_UsesTheFormats_AndNullIsEmpty()
    {
        var result = Fill(new ExcelTemplateSample("Owed: {{total | money}} on {{day | date}} {{note}}."), Data("""{ "total": 1234.5, "day": "2026-11-02", "note": null, "lines": [] }"""));

        Assert.StartsWith("\"Owed: €1,234.50 on 02 Nov 2026 .\"", Csv(result.Content!), StringComparison.Ordinal);
    }

    [Fact]
    public void ManyRows_AreWritten()
    {
        var lines = string.Join(',', Enumerable.Range(1, ExcelTemplate.MaxRows).Select(i => $$"""{"date":"2026-11-02","description":"Line {{i}}","amount":{{i}}}"""));

        var result = Fill(new ExcelTemplateSample(), Data("{ \"customer\": { \"name\": \"A\" }, \"lines\": [" + lines + "] }"));

        Assert.Equal(ExcelTemplate.MaxRows, Assert.Single(result.Rows).Rows);
        Assert.Contains("ref=\"A5:D100005\"", Part(result.Content!, "xl/tables/table1.xml"), StringComparison.Ordinal);
        Assert.Contains("<row r=\"100005\"", Part(result.Content!, Sheet1), StringComparison.Ordinal);
    }

    // Data that doesn't fit --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{ "lines": [] }""", "excel.value_missing", "cell A1")]
    [InlineData("""{ "customer": { "name": "A" } }""", "excel.list_missing", "lines")]
    [InlineData("""{ "customer": { "name": "A" }, "lines": "SECRET" }""", "excel.list_invalid", "lines")]
    [InlineData("""{ "customer": { "name": "A" }, "lines": [ "SECRET" ] }""", "excel.row_invalid", "Item 1")]
    [InlineData("""{ "customer": { "name": "A" }, "lines": [ { }, { "date": "SECRET" } ] }""", "excel.value_invalid", "cell A6, item 2 (lines[].date)")]
    [InlineData("""{ "customer": { "name": "A" }, "lines": [ { "amount": { "x": "SECRET" } } ] }""", "excel.value_not_scalar", "cell C6, item 1")]
    [InlineData("""{ "customer": { "name": [ "SECRET" ] }, "lines": [] }""", "excel.value_not_scalar", "cell A1")]
    public void DataThatCantFillIt_IsNamedByPlace_NeverByValue(string json, string code, string place)
    {
        var result = Fill(new ExcelTemplateSample(), Data(json));

        Assert.Null(result.Content);
        var issue = Assert.Single(Issues(result));
        Assert.Equal(code, issue.Code);
        Assert.Contains(place, issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TooManyItems_AreRefused()
    {
        var lines = string.Join(',', Enumerable.Repeat("{}", ExcelTemplate.MaxRows + 1));

        var result = Fill(new ExcelTemplateSample(), Data("{ \"customer\": { \"name\": \"A\" }, \"lines\": [" + lines + "] }"));

        Assert.Equal("excel.too_many_rows", Assert.Single(Issues(result)).Code);
    }

    // Uploads that are refused -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("application/vnd.ms-office.vbaProject", "macros")]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.externalLink+xml", "links to other workbooks")]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.connections+xml", "data connections")]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.queryTable+xml", "queries")]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.pivotTable+xml", "pivot tables")]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.pivotCacheDefinition+xml", "pivot tables")]
    [InlineData("application/vnd.ms-excel.slicer+xml", "slicers")]
    [InlineData("application/vnd.ms-office.activeX+xml", "ActiveX")]
    [InlineData("application/vnd.openxmlformats-officedocument.oleObject", "embedded files")]
    [InlineData("application/vnd.ms-excel.threadedcomments+xml", "comment threads")]
    [InlineData("application/x-anything", "xl/extra.bin")]
    public void ContentVersoDoesNotKnow_IsRefusedByName(string contentType, string name) =>
        Assert.Contains(name, Problems(new ExcelTemplateSample().Add("xl/extra.bin", contentType, "x")), StringComparison.Ordinal);

    [Theory]
    [InlineData("image", "https://evil.example/a.png", false)]
    [InlineData("hyperlink", "file:///c:/a.exe", false)]
    [InlineData("hyperlink", "https://bank.example/", true)]
    [InlineData("hyperlink", "mailto:help@bank.example", true)]
    public void OnlyWebAndEmailLinks_PointOutside(string type, string target, bool accepted)
    {
        var template = new ExcelTemplateSample().Relate("xl/worksheets/_rels/sheet2.xml.rels",
            $"Id=\"x\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{type}\" Target=\"{target}\" TargetMode=\"External\"");

        Assert.Equal(accepted, Problems(template).Length == 0);
    }

    [Fact]
    public void AFormControlHiddenInTheNotesDrawing_IsRefused() =>
        Assert.Contains("form controls", Problems(new ExcelTemplateSample().With("xl/drawings/vmlDrawing1.vml", "\"Note\"", "\"Button\"")), StringComparison.Ordinal);

    [Theory]
    [InlineData("WEBSERVICE(\"https://x.example\")", "WEBSERVICE")]
    [InlineData("_xlfn.IMAGE(A1)", "IMAGE")]
    [InlineData("1+rtd(\"a\",,\"b\")", "rtd")]
    [InlineData("HYPERLINK(A1)", "HYPERLINK")]
    [InlineData("cmd|'/c calc'!A0", "DDE")]
    public void FormulasThatReachOutside_AreRefused(string formula, string name) =>
        Assert.Contains(name, Problems(Formula(formula)), StringComparison.Ordinal);

    [Theory]
    [InlineData("SUM(Statement!C6:C6)")]
    [InlineData("SUM(Statement!C6:C1000)")]
    [InlineData("SUM(Statement!$C$2:$C$6)")]
    [InlineData("'Statement'!C6")]
    [InlineData("statement!C20")]
    [InlineData("SUM(Statement!6:6)")]
    [InlineData("SUM(Statement:Summary!C6)")]
    public void AFormulaThatWouldNotGrow_IsRefused(string formula) =>
        Assert.Contains("would not grow", Problems(Formula(formula)), StringComparison.Ordinal);

    [Theory]
    [InlineData("SUM(Statement!C:C)")]
    [InlineData("SUM(Lines[Amount])")]
    [InlineData("Statement!C5&amp;\" C6 and Statement!C6\"")]
    [InlineData("SUM(C6:C10)")] // on its own sheet, which has no repeating row
    [InlineData("LOG10(5)+SUM(Lines[C6])")]
    public void FormulasThatGrowOrPointElsewhere_AreAccepted(string formula) => Assert.Empty(Problems(Formula(formula)));

    [Fact]
    public void ALinkedTextBox_MayHoldACopyOfItsCellsPlaceholder()
    {
        static ExcelTemplateSample Box(string link) => new ExcelTemplateSample().With("xl/drawings/drawing1.xml", "</xdr:wsDr>",
            $"<xdr:twoCellAnchor><xdr:from><xdr:col>0</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>2</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>1</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>4</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to><xdr:sp macro=\"\" textlink=\"{link}\"><xdr:nvSpPr><xdr:cNvPr id=\"3\" name=\"Box\"/><xdr:cNvSpPr/></xdr:nvSpPr><xdr:spPr/><xdr:txBody><a:bodyPr/><a:p><a:r><a:t>{{{{customer.name}}}}</a:t></a:r></a:p></xdr:txBody></xdr:sp><xdr:clientData/></xdr:twoCellAnchor></xdr:wsDr>");

        Assert.Empty(ExcelTemplate.Inspect(Box("Statement!$A$1").ToBytes()).Problems);
        Assert.Contains("outside the cells", Assert.Single(ExcelTemplate.Inspect(Box("").ToBytes()).Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void AMistakeOnTheSheet_IsNamedWithItsPlace()
    {
        static ExcelTemplateSample With(string part, string old, string changed) => new ExcelTemplateSample().With(part, old, changed);
        const string description = "{{lines[].description}}";
        (ExcelTemplateSample Template, string Message)[] cases =
        [
            (With(Sheet1, "</row></sheetData>", "</row><row r=\"7\"><c r=\"A7\"><v>1</v></c></row></sheetData>"), "row 7 is below the repeating row 6"),
            (With(Strings, "<t>Total</t>", "<t>{{lines[].x}}</t>"), "rows 2 and 6 both use a list"),
            (With(Strings, description, "{{others[].description}}"), "it uses two lists"),
            (With(Strings, description, "{{lines[0].description}}"), "cell B6: '{{lines[0].description}}' isn't a placeholder"),
            (With(Strings, description, "{{lines[].description"), "cell B6: a placeholder isn't closed"),
            (With(Strings, description, "No. {{lines[].description | text}}"), "cell B6: '| text' works only"),
            (With(Sheet1, "<c r=\"A6\" s=\"1\"", "<c r=\"A6\" s=\"2\""), "cell A6: the cell shows no date"),
            (With(Sheet1, "SUM(Lines[Amount])", "SUM({{total}})"), "cell C2: a formula can't hold a placeholder"),
            (With(Sheet1, "SUM(Lines[Amount])", "SUM(C6:C6)"), "cell C2: C6:C6 points at the repeating row"),
            (With(Sheet1, "<f>SUM(Lines[Amount])</f>", "<f t=\"shared\" ref=\"C2:C4\" si=\"0\">B4</f>"), "cell C2: B4 points at the repeating row"),
            (With(Sheet1, "<f>Lines[[#This Row],[Amount]]*0.81</f>", "<f>C6*0.81</f>"), "cell D6: a formula in the repeating row"),
            (With(Sheet1, "</sheetData>", "</sheetData><mergeCells count=\"1\"><mergeCell ref=\"A6:B6\"/></mergeCells>"), "merged cells reach the repeating row 6"),
            (With("xl/tables/table1.xml", "ref=\"A5:D6\"", "ref=\"A5:D9\""), "the table 'Lines' must have its headers above row 6"),
            (With(ChartPart, "$C$6:$C$6", "$C$6:$C$60"), "A chart: $C$6:$C$60 reaches below the repeating row 6"),
            (With(ChartPart, "<c:plotArea>", "<c:title><c:tx><c:rich><a:p><a:r><a:t>{{customer.name}}</a:t></a:r></a:p></c:rich></c:tx></c:title><c:plotArea>"), "outside the cells"),
            (With(WorkbookPart, "<workbookPr", "<workbookPr date1904=\"1\""), "1904"),
            // The second sheet's chart starts in row 10; with a repeating row 2 the data would run under it.
            (With(Sheet2, "</row></sheetData>", SecondRow), "a picture or chart starts below the repeating row 2"),
        ];

        Assert.All(cases, c => Assert.Contains(c.Message, Problems(c.Template), StringComparison.Ordinal));
    }

    [Fact]
    public void AWorkbookWithoutPlaceholders_OrNoWorkbookAtAll_IsRefused()
    {
        var plain = ExcelWorkbookWriter.Create("Data", ["A"], [[ExcelCell.FromText("x")]]);

        Assert.Contains("no placeholders", Assert.Single(ExcelTemplate.Inspect(plain).Problems), StringComparison.Ordinal);
        Assert.Contains("isn't an Excel workbook", Assert.Single(ExcelTemplate.Inspect("hello"u8.ToArray()).Problems), StringComparison.Ordinal);
        Assert.Contains("password", Assert.Single(ExcelTemplate.Inspect([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0]).Problems), StringComparison.Ordinal);
        Assert.Null(ExcelTemplate.Fill(plain, Data("{}"), FormatOptions.Default));
    }

    [Fact]
    public void AZipBomb_OrADtd_IsRefused()
    {
        var bomb = new ExcelTemplateSample().Add("xl/theme/theme1.xml", "application/vnd.openxmlformats-officedocument.theme+xml", new string(' ', (16 * 1024 * 1024) + 1));

        Assert.Contains("too large", Problems(bomb), StringComparison.Ordinal);
        Assert.Contains("isn't an Excel workbook", Problems(new ExcelTemplateSample().With(Sheet1, "<worksheet", "<!DOCTYPE x [<!ENTITY a \"b\">]><worksheet")), StringComparison.Ordinal);
    }
}
