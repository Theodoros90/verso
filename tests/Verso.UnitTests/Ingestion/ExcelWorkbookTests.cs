using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Verso.Application.Executions;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Ingestion;

public sealed class ExcelWorkbookTests
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string OfficeRels = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>A minimal .xlsx, as Excel lays it out: workbook, its relationships, one or more sheets, shared strings and styles.</summary>
    internal static byte[] Workbook(
        string sheetData, string[]? strings = null, string? numFmts = null, string cellXfs = """<xf numFmtId="0"/>""",
        string? sheets = null, string workbookPr = "", (string Name, string Data)[]? extraSheets = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(xml);
            }

            Add("[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>""");
            Add("_rels/.rels", $"""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{OfficeRels}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            var extra = extraSheets ?? [];
            var sheetList = sheets ?? """<sheet name="Sheet1" sheetId="1" r:id="rId1"/>""" + string.Concat(extra.Select((s, i) => $"""<sheet name="{s.Name}" sheetId="{i + 2}" r:id="rId{i + 10}"/>"""));
            Add("xl/workbook.xml", $"""<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="{Main}" xmlns:r="{OfficeRels}">{workbookPr}<sheets>{sheetList}</sheets></workbook>""");
            Add("xl/_rels/workbook.xml.rels", $"""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{OfficeRels}/worksheet" Target="worksheets/sheet1.xml"/>{string.Concat(extra.Select((_, i) => $"""<Relationship Id="rId{i + 10}" Type="{OfficeRels}/worksheet" Target="/xl/worksheets/extra{i}.xml"/>"""))}<Relationship Id="rId2" Type="{OfficeRels}/sharedStrings" Target="sharedStrings.xml"/><Relationship Id="rId3" Type="{OfficeRels}/styles" Target="styles.xml"/></Relationships>""");
            Add("xl/worksheets/sheet1.xml", $"""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="{Main}"><sheetData>{sheetData}</sheetData></worksheet>""");
            foreach (var (s, i) in extra.Select((s, i) => (s, i)))
            {
                Add($"xl/worksheets/extra{i}.xml", $"""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="{Main}"><sheetData>{s.Data}</sheetData></worksheet>""");
            }

            Add("xl/sharedStrings.xml", $"""<?xml version="1.0" encoding="UTF-8"?><sst xmlns="{Main}">{string.Concat((strings ?? []).Select(s => s.StartsWith('<') ? $"<si>{s}</si>" : $"<si><t>{s}</t></si>"))}</sst>""");
            Add("xl/styles.xml", $"""<?xml version="1.0" encoding="UTF-8"?><styleSheet xmlns="{Main}">{numFmts}<cellStyleXfs count="1"><xf numFmtId="14"/></cellStyleXfs><cellXfs>{cellXfs}</cellXfs></styleSheet>""");
        }

        return buffer.ToArray();
    }

    private static string Csv(byte[] workbook)
    {
        var (csv, problem) = ExcelWorkbook.ToCsv(workbook);
        Assert.Null(problem);
        return csv!;
    }

    [Fact]
    public void FirstSheet_BecomesCsv_WithSharedAndInlineStrings_NumbersAndBooleans()
    {
        var csv = Csv(Workbook(
            """
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="s"><v>2</v></c><c r="D1" t="inlineStr"><is><t>Paid</t></is></c></row>
            <row r="2"><c r="A2" t="s"><v>3</v></c><c r="B2"><v>1234.5</v></c><c r="C2"><v>0.30000000000000004</v></c><c r="D2" t="b"><v>1</v></c></row>
            """,
            strings: ["Name", "Amount", "Rate", "Maria Ioannou"]));
        Assert.Equal("Name,Amount,Rate,Paid\r\nMaria Ioannou,1234.5,0.3,TRUE\r\n", csv);
    }

    [Fact]
    public void MissingCells_AreEmptyFields_AndEmptyRowsAreLeftOut()
    {
        var csv = Csv(Workbook(
            """
            <row r="1"><c r="A1" t="inlineStr"><is><t>a</t></is></c><c r="C1" t="inlineStr"><is><t>c</t></is></c></row>
            <row r="2"><c r="A2" s="0"/></row>
            <row r="4"><c r="C4"><v>3</v></c></row>
            """));
        Assert.Equal("a,,c\r\n,,3\r\n", csv);
    }

    [Fact]
    public void Fields_AreQuoted_WhenTheyHoldSeparatorsQuotesOrLineBreaks()
    {
        var csv = Csv(Workbook(
            """<row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="s"><v>2</v></c><c r="D1" t="s"><v>3</v></c></row>""",
            strings: ["Smith, John", "say &quot;hi&quot;", "line1\nline2", "a;b"]));
        Assert.Equal("\"Smith, John\",\"say \"\"hi\"\"\",\"line1\nline2\",\"a;b\"\r\n", csv);
    }

    [Fact]
    public void RichText_IsJoined_AndPhoneticHintsLeftOut()
    {
        var csv = Csv(Workbook(
            """<row r="1"><c r="A1" t="s"><v>0</v></c></row>""",
            strings: ["<r><t>Bold</t></r><r><t xml:space=\"preserve\"> part</t></r><rPh sb=\"0\" eb=\"1\"><t>hint</t></rPh>"]));
        Assert.Equal("Bold part\r\n", csv);
    }

    [Fact]
    public void DateFormattedNumbers_BecomeIsoDatesAndTimes()
    {
        var csv = Csv(Workbook(
            """<row r="1"><c r="A1" s="1"><v>46014</v></c><c r="B1" s="2"><v>46014.5</v></c><c r="C1" s="3"><v>0.75</v></c><c r="D1" s="4"><v>46014</v></c><c r="E1" s="5"><v>1.5</v></c></row>""",
            numFmts: """<numFmts count="3"><numFmt numFmtId="164" formatCode="dd/mm/yyyy hh:mm"/><numFmt numFmtId="165" formatCode="&quot;Day&quot; 0.00"/><numFmt numFmtId="166" formatCode="[h]:mm"/></numFmts>""",
            cellXfs: """<xf numFmtId="0"/><xf numFmtId="14"/><xf numFmtId="164"/><xf numFmtId="21"/><xf numFmtId="165"/><xf numFmtId="166"/>"""));
        // 46014 = 2025-12-23; style 4 is a number format with "Day" as quoted text, not a date; 1.5 is 1 January 1900 at noon, as Excel shows it
        Assert.Equal("2025-12-23,2025-12-23T12:00:00,18:00:00,46014,1900-01-01T12:00:00\r\n", csv);
    }

    [Fact]
    public void Date1904Workbooks_CountFrom1904()
    {
        var csv = Csv(Workbook("""<row r="1"><c r="A1" s="1"><v>1</v></c></row>""", cellXfs: """<xf numFmtId="0"/><xf numFmtId="14"/>""", workbookPr: """<workbookPr date1904="1"/>"""));
        Assert.Equal("1904-01-02\r\n", csv);
    }

    [Fact]
    public void HiddenSheets_AreSkipped_TheFirstVisibleOneIsRead()
    {
        var workbook = Workbook(
            """<row r="1"><c r="A1" t="inlineStr"><is><t>hidden</t></is></c></row>""",
            sheets: """<sheet name="Hidden" sheetId="1" state="hidden" r:id="rId1"/><sheet name="Data" sheetId="2" r:id="rId10"/>""",
            extraSheets: [("Data", """<row r="1"><c r="A1" t="inlineStr"><is><t>visible</t></is></c></row>""")]);
        Assert.Equal("visible\r\n", Csv(workbook));
    }

    [Fact]
    public void FormulaCells_UseTheSavedValue_AndErrorsTheirCode()
    {
        var csv = Csv(Workbook("""<row r="1"><c r="A1"><f>1+1</f><v>2</v></c><c r="B1" t="str"><f>"a"&amp;"b"</f><v>ab</v></c><c r="C1" t="e"><v>#N/A</v></c></row>"""));
        Assert.Equal("2,ab,#N/A\r\n", csv);
    }

    [Fact]
    public void NotAWorkbook_AnOldXls_AndAnEmptySheet_AreReported()
    {
        Assert.Equal("workbook.unreadable", ExcelWorkbook.ToCsv(Encoding.UTF8.GetBytes("a,b\n1,2")).Problem!.Code);
        Assert.Equal("workbook.protected", ExcelWorkbook.ToCsv([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]).Problem!.Code);
        Assert.Equal("workbook.empty", ExcelWorkbook.ToCsv(Workbook("")).Problem!.Code);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("hello.txt");
        }

        Assert.Equal("workbook.unreadable", ExcelWorkbook.ToCsv(buffer.ToArray()).Problem!.Code);
    }

    [Fact]
    public void ADtd_IsRefused()
    {
        var workbook = Workbook("""<row r="1"><c r="A1" t="s"><v>0</v></c></row>""", strings: ["x"]);
        // replace the shared strings with a part that declares an entity
        using var buffer = new MemoryStream();
        buffer.Write(workbook);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry("xl/sharedStrings.xml")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("xl/sharedStrings.xml").Open());
            writer.Write($"""<?xml version="1.0"?><!DOCTYPE sst [<!ENTITY e "boom">]><sst xmlns="{Main}"><si><t>&e;</t></si></sst>""");
        }

        Assert.Equal("workbook.unreadable", ExcelWorkbook.ToCsv(buffer.ToArray()).Problem!.Code);
    }

    [Fact]
    public void TooManyColumns_OrRows_AreRefused()
    {
        Assert.Equal("workbook.too_large", ExcelWorkbook.ToCsv(Workbook("""<row r="1"><c r="IW1"><v>1</v></c></row>""")).Problem!.Code);

        var rows = new StringBuilder();
        for (var r = 1; r <= ExcelWorkbook.MaxRows + 2; r++)
        {
            rows.Append(System.Globalization.CultureInfo.InvariantCulture, $"""<row r="{r}"><c r="A{r}"><v>{r}</v></c></row>""");
        }

        var problem = ExcelWorkbook.ToCsv(Workbook(rows.ToString())).Problem!;
        Assert.Equal("workbook.too_large", problem.Code);
        Assert.Contains("10,000", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Messages_NeverEchoCellValues()
    {
        var problem = ExcelWorkbook.ToCsv(Workbook("""<row r="1"><c r="A1" t="s"><v>7</v></c></row>""", strings: ["SECRET"])).Problem!;
        Assert.Equal("workbook.unreadable", problem.Code);
        Assert.DoesNotContain("SECRET", problem.Message, StringComparison.Ordinal);
    }

    private static readonly string[] SdkStrings = ["Customer", "Balance", "Since", "Elena Christou"];

    /// <summary>A workbook written by the Open XML SDK (another producer than the hand-built ones above): shared strings, a date style, a hidden first sheet.</summary>
    [Fact]
    public void AWorkbookWrittenByTheOpenXmlSdk_IsRead()
    {
        using var buffer = new MemoryStream();
        using (var document = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Create(buffer, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new DocumentFormat.OpenXml.Spreadsheet.Workbook();
            var styles = workbookPart.AddNewPart<DocumentFormat.OpenXml.Packaging.WorkbookStylesPart>();
            styles.Stylesheet = new DocumentFormat.OpenXml.Spreadsheet.Stylesheet(
                new DocumentFormat.OpenXml.Spreadsheet.CellFormats(
                    new DocumentFormat.OpenXml.Spreadsheet.CellFormat { NumberFormatId = 0 },
                    new DocumentFormat.OpenXml.Spreadsheet.CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }));
            var shared = workbookPart.AddNewPart<DocumentFormat.OpenXml.Packaging.SharedStringTablePart>();
            shared.SharedStringTable = new DocumentFormat.OpenXml.Spreadsheet.SharedStringTable(
                SdkStrings.Select(t => new DocumentFormat.OpenXml.Spreadsheet.SharedStringItem(new DocumentFormat.OpenXml.Spreadsheet.Text(t))));

            DocumentFormat.OpenXml.Spreadsheet.Cell Shared(string reference, int index) =>
                new() { CellReference = reference, DataType = DocumentFormat.OpenXml.Spreadsheet.CellValues.SharedString, CellValue = new(index.ToString(System.Globalization.CultureInfo.InvariantCulture)) };

            var hidden = workbookPart.AddNewPart<DocumentFormat.OpenXml.Packaging.WorksheetPart>();
            hidden.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(new DocumentFormat.OpenXml.Spreadsheet.SheetData(
                new DocumentFormat.OpenXml.Spreadsheet.Row(Shared("A1", 3)) { RowIndex = 1 }));
            var data = workbookPart.AddNewPart<DocumentFormat.OpenXml.Packaging.WorksheetPart>();
            data.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(new DocumentFormat.OpenXml.Spreadsheet.SheetData(
                new DocumentFormat.OpenXml.Spreadsheet.Row(Shared("A1", 0), Shared("B1", 1), Shared("C1", 2)) { RowIndex = 1 },
                new DocumentFormat.OpenXml.Spreadsheet.Row(
                    Shared("A2", 3),
                    new DocumentFormat.OpenXml.Spreadsheet.Cell { CellReference = "B2", CellValue = new("1520.4") },
                    new DocumentFormat.OpenXml.Spreadsheet.Cell { CellReference = "C2", StyleIndex = 1, CellValue = new("45658") }) { RowIndex = 2 }));

            workbookPart.Workbook.AppendChild(new DocumentFormat.OpenXml.Spreadsheet.Sheets(
                new DocumentFormat.OpenXml.Spreadsheet.Sheet { Id = workbookPart.GetIdOfPart(hidden), SheetId = 1, Name = "Notes", State = DocumentFormat.OpenXml.Spreadsheet.SheetStateValues.Hidden },
                new DocumentFormat.OpenXml.Spreadsheet.Sheet { Id = workbookPart.GetIdOfPart(data), SheetId = 2, Name = "Customers" }));
        }

        Assert.Equal("Customer,Balance,Since\r\nElena Christou,1520.4,2025-01-01\r\n", Csv(buffer.ToArray()));
    }

    [Fact]
    public void TheCsv_ParsesAsEveryRowOfTheSheet()
    {
        var (csv, _) = ExcelWorkbook.ToCsv(Workbook(
            """
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="s"><v>2</v></c></row>
            <row r="2"><c r="A2" t="s"><v>3</v></c><c r="B2"><v>100</v></c><c r="C2" s="1"><v>46014</v></c></row>
            <row r="3"><c r="A3" t="s"><v>4</v></c><c r="B3"><v>250.75</v></c><c r="C3" s="1"><v>46015</v></c></row>
            """,
            strings: ["name", "amount", "due", "Maria Ioannou", "Andreas Georgiou, Ltd"],
            cellXfs: """<xf numFmtId="0"/><xf numFmtId="14"/>"""));

        using var config = JsonDocument.Parse("""{ "format": "auto", "records": "all", "listField": "customers" }""");
        using var data = JsonDocument.Parse(JsonSerializer.Serialize(new { content = csv }));
        var result = RecordParser.Parse(config.RootElement, data.RootElement);
        Assert.Null(result.Issue);
        Assert.Equal("csv", result.Format);
        Assert.Equal(2, result.Records);
        Assert.Equal(
            """{"customers":[{"name":"Maria Ioannou","amount":100,"due":"2025-12-23"},{"name":"Andreas Georgiou, Ltd","amount":250.75,"due":"2025-12-24"}]}""",
            result.Data!.Value.GetRawText());
    }
}
