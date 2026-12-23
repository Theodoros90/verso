using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Ingestion;

/// <summary>
/// The workbook writer of Generate Excel and Add rows to Excel (ADR 0065). Every file is read back with Verso's own reader (<see cref="ExcelWorkbook"/>) and
/// checked against the Open XML SDK's schema validator, which is an independent reader of the format. No file saved by Excel itself was tried.
/// </summary>
public sealed class ExcelWorkbookWriterTests
{
    private static readonly string[] Headers = ["Customer", "Amount", "Paid", "Due"];

    private static ExcelCell Date(string text) => ExcelCell.TryParseDate(text, out var cell) ? cell : throw new InvalidOperationException(text);

    private static IReadOnlyList<ExcelCell> Row(string name, double amount, bool paid, string due) =>
        [ExcelCell.FromText(name), ExcelCell.FromNumber(amount), ExcelCell.FromBoolean(paid), Date(due)];

    private static string Csv(byte[] workbook)
    {
        var (csv, problem) = ExcelWorkbook.ToCsv(workbook);
        Assert.Null(problem);
        return csv!;
    }

    private static List<string> Validate(byte[] workbook)
    {
        using var stream = new MemoryStream(workbook);
        using var document = SpreadsheetDocument.Open(stream, isEditable: false);
        return [.. new OpenXmlValidator().Validate(document).Select(e => $"{e.Path?.XPath}: {e.Description}")];
    }

    private static void AssertValid(byte[] workbook)
    {
        var errors = Validate(workbook);
        Assert.True(errors.Count == 0, string.Join("; ", errors));
    }

    [Fact]
    public void ANewWorkbook_ReadsBackWithItsHeaderAndTypedValues()
    {
        var bytes = ExcelWorkbookWriter.Create("Ledger", Headers, [Row("Kestrel Logistics Ltd", 4031.33, true, "2026-12-02"), Row("Halcyon, Ltd", 12.5, false, "2026-01-31T09:30:00")]);

        Assert.Equal(
            "Customer,Amount,Paid,Due\r\nKestrel Logistics Ltd,4031.33,TRUE,2026-12-02\r\n\"Halcyon, Ltd\",12.5,FALSE,2026-01-31T09:30:00\r\n",
            Csv(bytes));
        AssertValid(bytes);
    }

    [Fact]
    public void ANewWorkbook_NamesItsSheet_FreezesTheHeaderAndMakesItBold()
    {
        var bytes = ExcelWorkbookWriter.Create("Ledger", ["A"], [[ExcelCell.FromText("x")]]);

        using var stream = new MemoryStream(bytes);
        using var document = SpreadsheetDocument.Open(stream, isEditable: false);
        var sheet = Assert.Single(document.WorkbookPart!.Workbook!.Sheets!.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>());
        Assert.Equal("Ledger", sheet.Name!.Value);
        var part = (WorksheetPart)document.WorkbookPart.GetPartById(sheet.Id!.Value!);
        Assert.NotNull(part.Worksheet!.GetFirstChild<DocumentFormat.OpenXml.Spreadsheet.SheetViews>()!.Descendants<DocumentFormat.OpenXml.Spreadsheet.Pane>().Single());
        var header = part.Worksheet.Descendants<DocumentFormat.OpenXml.Spreadsheet.Cell>().First();
        Assert.Equal(3u, header.StyleIndex!.Value); // the bold cell format
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+SUM(A1:A9)")]
    [InlineData("-2+3")]
    [InlineData("@A1")]
    [InlineData("=HYPERLINK(\"http://evil.example\",\"x\")")]
    public void TextThatLooksLikeAFormula_IsStoredAsText(string text)
    {
        var bytes = ExcelWorkbookWriter.Create("Data", ["Note"], [[ExcelCell.FromText(text)]]);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = reader.ReadToEnd();
        Assert.DoesNotContain("<f>", xml, StringComparison.Ordinal);
        Assert.Contains("t=\"inlineStr\"", xml, StringComparison.Ordinal);
        Assert.Equal(text.Contains('"', StringComparison.Ordinal) || text.Contains(',', StringComparison.Ordinal) ? "Note\r\n\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"\r\n" : "Note\r\n" + text + "\r\n", Csv(bytes));
        AssertValid(bytes);
    }

    [Fact]
    public void CharactersXmlCantCarry_AreDroppedInsteadOfBreakingTheFile()
    {
        var bytes = ExcelWorkbookWriter.Create("Data", ["Note"], [[ExcelCell.FromText("a\u0001b\u000Bc\uD800d")]]);

        Assert.Equal("Note\r\nabcd\r\n", Csv(bytes));
        AssertValid(bytes);
    }

    [Fact]
    public void TextWithLeadingSpacesAndNewLines_IsKept()
    {
        var bytes = ExcelWorkbookWriter.Create("Data", ["Note"], [[ExcelCell.FromText("  two lines\nnext  ")]]);

        Assert.Equal("Note\r\n\"  two lines\nnext  \"\r\n", Csv(bytes));
    }

    [Fact]
    public void AnEmptyCell_IsLeftOut_AndTheRowKeepsItsColumns()
    {
        var bytes = ExcelWorkbookWriter.Create("Data", ["A", "B", "C"], [[ExcelCell.FromText("x"), ExcelCell.Empty, ExcelCell.FromNumber(3)]]);

        Assert.Equal("A,B,C\r\nx,,3\r\n", Csv(bytes));
    }

    [Fact]
    public void NoHeader_WritesOnlyTheRows()
    {
        var bytes = ExcelWorkbookWriter.Create("Data", [], [[ExcelCell.FromText("x")]]);

        Assert.Equal("x\r\n", Csv(bytes));
        AssertValid(bytes);
    }

    [Theory]
    [InlineData("1899-12-31")]
    [InlineData("0001-01-01")]
    [InlineData("2026-13-01")]
    [InlineData("02/12/2026")]
    [InlineData("")]
    public void ADateExcelCantShow_IsNotADate(string text) => Assert.False(ExcelCell.TryParseDate(text, out _));

    [Fact]
    public void Dates_AreWrittenAsExcelSerialNumbers()
    {
        Assert.True(ExcelCell.TryParseDate("2026-12-02", out var date));
        Assert.Equal(ExcelCellKind.Date, date.Kind);
        Assert.Equal(46_358d, date.Number);
        Assert.True(ExcelCell.TryParseDate("1900-03-01", out var first));
        Assert.Equal(61d, first.Number);
        Assert.True(ExcelCell.TryParseDate("2026-12-02T12:00:00", out var noon));
        Assert.Equal(ExcelCellKind.DateTime, noon.Kind);
        Assert.Equal(46_358.5d, noon.Number);
    }

    [Theory]
    [InlineData("Data", null)]
    [InlineData("A sheet (2026)", null)]
    [InlineData("", "The sheet name is 1 to 31 characters.")]
    [InlineData("0123456789012345678901234567890X", "The sheet name is 1 to 31 characters.")]
    [InlineData("a/b", "The sheet name can't contain [ ] : * ? / \\ or start or end with an apostrophe.")]
    [InlineData("a:b", "The sheet name can't contain [ ] : * ? / \\ or start or end with an apostrophe.")]
    [InlineData("'quoted", "The sheet name can't contain [ ] : * ? / \\ or start or end with an apostrophe.")]
    public void SheetNames_FollowExcelsRules(string name, string? problem) => Assert.Equal(problem, ExcelWorkbookWriter.ValidateSheetName(name));

    [Fact]
    public void AppendedRows_GoBelowTheLastRow_AndEverythingElseIsKept()
    {
        var original = ExcelWorkbookWriter.Create("Ledger", Headers, [Row("First", 1, true, "2026-01-01")]);

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(original, Headers, [Row("Second", 2.5, false, "2026-02-02"), Row("Third", 3, true, "2026-03-03")]);

        Assert.Null(problem);
        Assert.Equal(
            "Customer,Amount,Paid,Due\r\nFirst,1,TRUE,2026-01-01\r\nSecond,2.5,FALSE,2026-02-02\r\nThird,3,TRUE,2026-03-03\r\n",
            Csv(updated!));
        AssertValid(updated!);
        using var before = new ZipArchive(new MemoryStream(original), ZipArchiveMode.Read);
        using var after = new ZipArchive(new MemoryStream(updated!), ZipArchiveMode.Read);
        Assert.Equal(before.Entries.Select(e => e.FullName).Order(), after.Entries.Select(e => e.FullName).Order());
        foreach (var name in new[] { "xl/workbook.xml", "[Content_Types].xml", "_rels/.rels", "xl/_rels/workbook.xml.rels" })
        {
            Assert.Equal(Read(before, name), Read(after, name));
        }
    }

    [Fact]
    public void AppendedRowsWithoutDates_LeaveTheStylesAsTheyWere()
    {
        var original = ExcelWorkbookWriter.Create("Ledger", ["Customer", "Amount"], [[ExcelCell.FromText("First"), ExcelCell.FromNumber(1)]]);

        var (updated, _) = ExcelWorkbookWriter.AppendRows(original, ["Customer", "Amount"], [[ExcelCell.FromText("Second"), ExcelCell.FromNumber(2)]]);

        using var before = new ZipArchive(new MemoryStream(original), ZipArchiveMode.Read);
        using var after = new ZipArchive(new MemoryStream(updated!), ZipArchiveMode.Read);
        Assert.Equal(Read(before, "xl/styles.xml"), Read(after, "xl/styles.xml"));
    }

    [Fact]
    public void AppendedRows_KeepTheDimensionOfTheSheetUpToDate()
    {
        var original = ExcelWorkbookWriter.Create("Ledger", Headers, [Row("First", 1, true, "2026-01-01")]);

        var (updated, _) = ExcelWorkbookWriter.AppendRows(original, Headers, [Row("Second", 2, false, "2026-02-02")]);

        using var zip = new ZipArchive(new MemoryStream(updated!), ZipArchiveMode.Read);
        Assert.Contains("<dimension ref=\"A1:D3\"", Read(zip, "xl/worksheets/sheet1.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void ASheetWithoutValues_GetsTheHeaderFirst()
    {
        var empty = ExcelWorkbookWriter.Create("Data", [], []);

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(empty, Headers, [Row("First", 1, true, "2026-01-01")]);

        Assert.Null(problem);
        Assert.Equal("Customer,Amount,Paid,Due\r\nFirst,1,TRUE,2026-01-01\r\n", Csv(updated!));
        AssertValid(updated!);
    }

    [Fact]
    public void AppendedDates_GetTheirOwnCellFormatsInAWorkbookThatHasOthers()
    {
        // The second producer: the Open XML SDK, with shared strings, a date style and a sheet that isn't the first part.
        var original = SdkWorkbook();

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(original, ["Name", "Joined"], [[ExcelCell.FromText("Dora"), Date("2026-05-17")]]);

        Assert.Null(problem);
        Assert.Equal("Name,Joined\r\nAnna,2025-01-01\r\nDora,2026-05-17\r\n", Csv(updated!));
        AssertValid(updated!);
        using var stream = new MemoryStream(updated!);
        using var document = SpreadsheetDocument.Open(stream, isEditable: false);
        var formats = document.WorkbookPart!.WorkbookStylesPart!.Stylesheet!.CellFormats!.Elements<DocumentFormat.OpenXml.Spreadsheet.CellFormat>().Count();
        Assert.Equal(4, formats); // the two it had, plus a date and a date-and-time format
    }

    [Fact]
    public void ANumberAppendedToAnSdkWorkbook_KeepsItsSharedStringsAndTheOtherSheet()
    {
        var original = SdkWorkbook();

        var (updated, _) = ExcelWorkbookWriter.AppendRows(original, ["Name", "Joined"], [[ExcelCell.FromText("Bo"), ExcelCell.FromNumber(7)]]);

        using var stream = new MemoryStream(updated!);
        using var document = SpreadsheetDocument.Open(stream, isEditable: false);
        Assert.Equal(2, document.WorkbookPart!.Workbook!.Sheets!.Count());
        Assert.NotNull(document.WorkbookPart.SharedStringTablePart);
        Assert.Equal("Name,Joined\r\nAnna,2025-01-01\r\nBo,7\r\n", Csv(updated!));
    }

    [Fact]
    public void ARowCountPastTheLimit_IsRefused()
    {
        var original = ExcelWorkbookWriter.Create("Data", ["A"], [[ExcelCell.FromText("x")]]);
        var many = Enumerable.Range(0, ExcelWorkbookWriter.MaxRows).Select(_ => (IReadOnlyList<ExcelCell>)[ExcelCell.FromText("y")]).ToList();

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(original, ["A"], many);

        Assert.Null(updated);
        Assert.Equal("workbook.too_large", problem!.Code);
    }

    [Fact]
    public void AnOlderOrProtectedFile_IsRefusedWithoutChangingIt()
    {
        byte[] compound = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0];

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(compound, ["A"], [[ExcelCell.FromText("x")]]);

        Assert.Null(updated);
        Assert.Equal("workbook.protected", problem!.Code);
    }

    [Theory]
    [InlineData("not a workbook")]
    [InlineData("")]
    public void SomethingThatIsNotAWorkbook_IsRefused(string text)
    {
        var (updated, problem) = ExcelWorkbookWriter.AppendRows(Encoding.UTF8.GetBytes(text), ["A"], [[ExcelCell.FromText("x")]]);

        Assert.Null(updated);
        Assert.Equal("workbook.unreadable", problem!.Code);
    }

    [Fact]
    public void AZipThatIsNotAWorkbook_IsRefused()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("readme.txt").Open());
            writer.Write("hello");
        }

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(buffer.ToArray(), ["A"], [[ExcelCell.FromText("x")]]);

        Assert.Null(updated);
        Assert.NotNull(problem);
    }

    [Fact]
    public void ASheetWithADocumentTypeDeclaration_IsRefused()
    {
        var original = ExcelWorkbookWriter.Create("Data", ["A"], [[ExcelCell.FromText("x")]]);
        using var buffer = new MemoryStream();
        buffer.Write(original);
        buffer.Position = 0;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open());
            writer.Write("<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY a \"aaaa\">]><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData/></worksheet>");
        }

        var (updated, problem) = ExcelWorkbookWriter.AppendRows(buffer.ToArray(), ["A"], [[ExcelCell.FromText("x")]]);

        Assert.Null(updated);
        Assert.Equal("workbook.unreadable", problem!.Code);
    }

    [Fact]
    public void ProblemMessages_NeverRepeatACellValue()
    {
        var (_, problem) = ExcelWorkbookWriter.AppendRows(Encoding.UTF8.GetBytes("secret-cell-value"), ["A"], [[ExcelCell.FromText("x")]]);

        Assert.DoesNotContain("secret", problem!.Message, StringComparison.Ordinal);
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] SdkWorkbook()
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new DocumentFormat.OpenXml.Spreadsheet.Workbook();
            var styles = workbookPart.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = new DocumentFormat.OpenXml.Spreadsheet.Stylesheet(
                new DocumentFormat.OpenXml.Spreadsheet.CellFormats(
                    new DocumentFormat.OpenXml.Spreadsheet.CellFormat { NumberFormatId = 0 },
                    new DocumentFormat.OpenXml.Spreadsheet.CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }));
            var shared = workbookPart.AddNewPart<SharedStringTablePart>();
            shared.SharedStringTable = new DocumentFormat.OpenXml.Spreadsheet.SharedStringTable(
                new DocumentFormat.OpenXml.Spreadsheet.SharedStringItem(new DocumentFormat.OpenXml.Spreadsheet.Text("Name")),
                new DocumentFormat.OpenXml.Spreadsheet.SharedStringItem(new DocumentFormat.OpenXml.Spreadsheet.Text("Joined")),
                new DocumentFormat.OpenXml.Spreadsheet.SharedStringItem(new DocumentFormat.OpenXml.Spreadsheet.Text("Anna")));

            DocumentFormat.OpenXml.Spreadsheet.Cell Shared(string reference, int index) =>
                new() { CellReference = reference, DataType = DocumentFormat.OpenXml.Spreadsheet.CellValues.SharedString, CellValue = new(index.ToString(System.Globalization.CultureInfo.InvariantCulture)) };

            var sheet = workbookPart.AddNewPart<WorksheetPart>();
            sheet.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(new DocumentFormat.OpenXml.Spreadsheet.SheetData(
                new DocumentFormat.OpenXml.Spreadsheet.Row(Shared("A1", 0), Shared("B1", 1)) { RowIndex = 1 },
                new DocumentFormat.OpenXml.Spreadsheet.Row(
                    Shared("A2", 2),
                    new DocumentFormat.OpenXml.Spreadsheet.Cell { CellReference = "B2", StyleIndex = 1, CellValue = new("45658") }) { RowIndex = 2 }));
            var other = workbookPart.AddNewPart<WorksheetPart>();
            other.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(new DocumentFormat.OpenXml.Spreadsheet.SheetData(
                new DocumentFormat.OpenXml.Spreadsheet.Row(Shared("A1", 2)) { RowIndex = 1 }));
            workbookPart.Workbook.AppendChild(new DocumentFormat.OpenXml.Spreadsheet.Sheets(
                new DocumentFormat.OpenXml.Spreadsheet.Sheet { Id = workbookPart.GetIdOfPart(sheet), SheetId = 1, Name = "People" },
                new DocumentFormat.OpenXml.Spreadsheet.Sheet { Id = workbookPart.GetIdOfPart(other), SheetId = 2, Name = "Notes" }));
            workbookPart.Workbook.Save();
        }

        return buffer.ToArray();
    }
}
