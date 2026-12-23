using System.Text.Json;
using Verso.Application.Executions;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Workflows;

/// <summary>The columns setting and the rows made from a run's list (Generate Excel and Add rows to Excel, ADR 0065).</summary>
public sealed class ExcelRowsTests
{
    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static IReadOnlyList<ExcelColumn> Columns(string text)
    {
        var (columns, problem) = ExcelRows.ParseColumns(text);
        Assert.Null(problem);
        return columns;
    }

    [Fact]
    public void Columns_AreHeaderEqualsPath_WithAnOptionalType()
    {
        var columns = Columns("Customer = name\nAmount = line.amount | number\n\nDue = due|DATE\n Note = note | text ");

        Assert.Equal(
            [("Customer", "name", ExcelColumnType.Auto), ("Amount", "line.amount", ExcelColumnType.Number), ("Due", "due", ExcelColumnType.Date), ("Note", "note", ExcelColumnType.Text)],
            columns.Select(c => (c.Header, c.Path, c.Type)));
    }

    [Theory]
    [InlineData("", "List at least one column, such as Name = customer.name.")]
    [InlineData("just a name", "'just a name' needs the form Header = data.path.")]
    [InlineData("A = ", "Column 'A': '' isn't a valid data path (such as amount or customer.name).")]
    [InlineData("A = bad path", "Column 'A': 'bad path' isn't a valid data path (such as amount or customer.name).")]
    [InlineData(" = name", "A column header is 1 to 255 characters, without line breaks.")]
    [InlineData("A = name | currency", "Column 'A': 'currency' isn't a type. Use text, number, date or auto.")]
    [InlineData("A = x\na = y", "The header 'a' is listed more than once.")]
    public void BadColumns_AreExplained(string text, string problem) => Assert.Equal(problem, ExcelRows.ParseColumns(text).Problem);

    [Fact]
    public void MoreThanFiftyColumns_AreRefused()
    {
        var text = string.Join('\n', Enumerable.Range(0, 51).Select(i => $"H{i} = f{i}"));

        Assert.Equal("At most 50 columns.", ExcelRows.ParseColumns(text).Problem);
    }

    [Fact]
    public void Rows_KeepTheKindOfEachValue_AndLeaveMissingValuesEmpty()
    {
        var data = Data("""{ "rows": [ { "name": "A", "amount": 12.5, "ok": true, "due": "2026-12-02", "skip": null }, { "name": "B" } ] }""");

        var (rows, issues) = ExcelRows.Build(data, "rows", Columns("Name = name\nAmount = amount\nOk = ok\nDue = due | date\nSkip = skip"));

        Assert.Empty(issues);
        Assert.Equal(
            [ExcelCellKind.Text, ExcelCellKind.Number, ExcelCellKind.Boolean, ExcelCellKind.Date, ExcelCellKind.Empty],
            rows![0].Select(c => c.Kind));
        Assert.Equal(12.5, rows[0][1].Number);
        Assert.Equal([ExcelCellKind.Text, ExcelCellKind.Empty, ExcelCellKind.Empty, ExcelCellKind.Empty, ExcelCellKind.Empty], rows[1].Select(c => c.Kind));
    }

    [Fact]
    public void ATextColumn_KeepsNumbersAndBooleansAsTheyAreWritten()
    {
        var data = Data("""{ "rows": [ { "iban": 123456, "flag": true, "zip": "01234" } ] }""");

        var (rows, _) = ExcelRows.Build(data, "rows", Columns("Iban = iban | text\nFlag = flag | text\nZip = zip"));

        Assert.Equal([("123456"), "TRUE", "01234"], rows![0].Select(c => c.Text));
        Assert.All(rows[0], c => Assert.Equal(ExcelCellKind.Text, c.Kind));
    }

    [Fact]
    public void ANumberColumn_ReadsTextWithInvariantNotationOnly()
    {
        var data = Data("""{ "rows": [ { "a": "12.5" }, { "a": " 3 " } ] }""");

        var (rows, issues) = ExcelRows.Build(data, "rows", Columns("A = a | number"));

        Assert.Empty(issues);
        Assert.Equal([12.5, 3], rows!.Select(r => r[0].Number));
        var (none, bad) = ExcelRows.Build(Data("""{ "rows": [ { "a": "1,234.50" } ] }"""), "rows", Columns("A = a | number"));
        Assert.Null(none);
        Assert.Equal("excel.value_invalid", Code(bad[0]));
    }

    [Fact]
    public void AMissingList_IsADataProblem()
    {
        var (rows, issues) = ExcelRows.Build(Data("""{ "other": [] }"""), "rows", Columns("A = a"));

        Assert.Null(rows);
        Assert.Equal("excel.list_missing", Code(Assert.Single(issues)));
    }

    [Fact]
    public void ANonListAndAnItemThatIsNotAnObject_AreDataProblems()
    {
        var (_, notList) = ExcelRows.Build(Data("""{ "rows": { "a": 1 } }"""), "rows", Columns("A = a"));
        Assert.Equal("excel.list_invalid", Code(Assert.Single(notList)));

        var (_, notObject) = ExcelRows.Build(Data("""{ "rows": [ { "a": 1 }, 5 ] }"""), "rows", Columns("A = a"));
        var issue = Assert.Single(notObject);
        Assert.Equal("excel.row_invalid", Code(issue));
        Assert.Contains("Item 2", Message(issue), StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyList_MakesNoRows()
    {
        var (rows, issues) = ExcelRows.Build(Data("""{ "rows": [] }"""), "rows", Columns("A = a"));

        Assert.Empty(issues);
        Assert.Empty(rows!);
    }

    [Fact]
    public void AGroupInACell_IsNotAValue()
    {
        var (rows, issues) = ExcelRows.Build(Data("""{ "rows": [ { "a": { "b": 1 } } ] }"""), "rows", Columns("A = a"));

        Assert.Null(rows);
        Assert.Equal("excel.value_not_scalar", Code(Assert.Single(issues)));
    }

    [Fact]
    public void ADateColumn_NeedsADateWrittenYearMonthDay()
    {
        var (_, issues) = ExcelRows.Build(Data("""{ "rows": [ { "d": "02/12/2026" }, { "d": 5 } ] }"""), "rows", Columns("D = d | date"));

        Assert.Equal(["excel.value_invalid", "excel.value_invalid"], issues.Select(Code));
    }

    [Fact]
    public void Issues_NameTheItemAndColumn_NeverTheValue()
    {
        var (_, issues) = ExcelRows.Build(Data("""{ "rows": [ { "amount": "SECRET-IBAN-VALUE" } ] }"""), "rows", Columns("Amount = amount | number"));

        var message = Message(Assert.Single(issues));
        Assert.Contains("Item 1", message, StringComparison.Ordinal);
        Assert.Contains("'Amount'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextLongerThanACell_IsADataProblem()
    {
        var data = Data("{ \"rows\": [ { \"a\": \"" + new string('x', ExcelWorkbookWriter.MaxCellTextLength + 1) + "\" } ] }");

        var (rows, issues) = ExcelRows.Build(data, "rows", Columns("A = a"));

        Assert.Null(rows);
        Assert.Equal("excel.value_too_long", Code(Assert.Single(issues)));
    }

    [Fact]
    public void NoMoreThanTwentyIssues_AreReported()
    {
        var items = string.Join(',', Enumerable.Range(0, 50).Select(_ => "{ \"a\": \"x\" }"));

        var (_, issues) = ExcelRows.Build(Data("{ \"rows\": [" + items + "] }"), "rows", Columns("A = a | number"));

        Assert.Equal(ExcelRows.MaxIssues, issues.Count);
    }

    [Fact]
    public void ATooLongList_IsRefusedBeforeAnyRowIsMade()
    {
        var items = string.Join(',', Enumerable.Repeat("{}", ExcelRows.MaxRows + 1));

        var (rows, issues) = ExcelRows.Build(Data("{ \"rows\": [" + items + "] }"), "rows", Columns("A = a"));

        Assert.Null(rows);
        Assert.Equal("excel.too_many_rows", Code(Assert.Single(issues)));
    }

    [Theory]
    [InlineData("ledger.xlsx", true)]
    [InlineData("Ledger.XLSX", true)]
    [InlineData("{{invoice.number}}-ledger.xlsx", true)]
    [InlineData("ledger.csv", false)]
    [InlineData("ledger", false)]
    [InlineData("", false)]
    [InlineData("a/b.xlsx", false)]
    [InlineData("{{invoice.number}}", false)]
    public void TheFileNameTemplate_MustEndInXlsx(string template, bool ok) => Assert.Equal(ok, AppendExcelStep.ValidateFileNameTemplate(template) is null);

    [Fact]
    public void TheFileName_IsFilledInFromTheData_AndMustStillEndInXlsx()
    {
        var data = Data("""{ "invoice": { "number": "INV-1", "ext": "csv" } }""");

        Assert.Equal("INV-1-ledger.xlsx", AppendExcelStep.ResolveFileName("{{invoice.number}}-ledger.xlsx", data).Name);
        var (name, issues) = AppendExcelStep.ResolveFileName("{{invoice.missing}}.xlsx", data);
        Assert.Null(name);
        Assert.Equal("excel.value_missing", Code(Assert.Single(issues)));
    }

    private static string Code(object issue) => (string)issue.GetType().GetProperty("code")!.GetValue(issue)!;

    private static string Message(object issue) => (string)issue.GetType().GetProperty("message")!.GetValue(issue)!;
}
