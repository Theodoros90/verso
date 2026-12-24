using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Executions;

/// <summary>Fixed-width files in the Parse step (ADR 0069). Synthetic data only.</summary>
public sealed class RecordParserFixedWidthTests
{
    private const string BankLayout = """
        [H = header]
        fileDate = 2-9   | date yyyyMMdd
        bank     = 10-13
        [D = rows[]]
        account  = 2-15
        amount   = 16-28 | number 2
        type     = 29
        [T = trailer]
        count    = 2-9   | number
        total    = 10-24 | number 2
        credits  = 25-39 | number 2
        """;

    private const string BankChecks = """
        trailer.count = count rows
        trailer.total = sum rows.amount
        trailer.credits = sum rows.amount where type = C
        """;

    private static string BankFile(string total = "000000000004000") => string.Join("\r\n",
        "H20261224SYNB",
        "DCY0000000000010000000001500C",
        "DCY0000000000020000000002500D",
        $"T00000002{total}000000000001500",
        "");

    private static JsonObject Config(string layout, string checks = "", string recordTypeAt = "1", string recordLength = "", string records = "one", string encoding = "utf-8") =>
        new()
        {
            ["source"] = "content",
            ["format"] = "fixed",
            ["encoding"] = encoding,
            ["records"] = records,
            ["listField"] = "rows",
            ["layout"] = layout,
            ["checks"] = checks,
            ["recordTypeAt"] = recordTypeAt,
            ["recordLength"] = recordLength,
        };

    private static ParseResult Run(JsonObject config, string content, string? contentEncoding = null)
    {
        var data = new JsonObject { ["content"] = content };
        if (contentEncoding is not null)
        {
            data[FlatTextFile.EncodingField] = contentEncoding;
        }

        return RecordParser.Parse(JsonSerializer.SerializeToElement(config), JsonSerializer.SerializeToElement(data));
    }

    private static JsonNode Data(ParseResult r)
    {
        Assert.True(r.Data is not null, r.Issue?.Code + ": " + r.Issue?.Message);
        return JsonNode.Parse(r.Data!.Value.GetRawText())!;
    }

    private static IReadOnlyList<RecordParser.LayoutProblem> Check(JsonObject config) =>
        RecordParser.CheckFixedLayout(JsonSerializer.SerializeToElement(config));

    [Fact]
    public void Sections_ReadHeaderDetailTrailer_WithImpliedDecimalsDatesAndChecks()
    {
        var r = Run(Config(BankLayout, BankChecks), BankFile());
        var data = Data(r);
        Assert.Equal("fixed", r.Format);
        Assert.Equal("2026-12-24", (string)data["header"]!["fileDate"]!);
        Assert.Equal("SYNB", (string)data["header"]!["bank"]!);
        var rows = data["rows"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.Equal("CY000000000001", (string)rows[0]!["account"]!);
        Assert.Equal(15.00m, (decimal)rows[0]!["amount"]!);
        Assert.Equal("D", (string)rows[1]!["type"]!);
        Assert.Equal(2m, (decimal)data["trailer"]!["count"]!);
        Assert.Equal(new Dictionary<string, int> { ["header"] = 1, ["rows"] = 2, ["trailer"] = 1 }, r.Sections);
    }

    [Fact]
    public void Check_ThatDoesNotHold_FailsWithoutValues()
    {
        var r = Run(Config(BankLayout, BankChecks), BankFile(total: "000000000004001"));
        Assert.Null(r.Data);
        Assert.Equal("parse.check_failed", r.Issue!.Code);
        Assert.Contains("sum of 'rows.amount'", r.Issue.Message, StringComparison.Ordinal);
        Assert.Contains("Check line 2", r.Issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("40", r.Issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_WithWhere_OnlyCountsMatchingRecords()
    {
        // credits in the trailer say 15.00; with type = D it would be 25.00.
        var r = Run(Config(BankLayout, "trailer.credits = sum rows.amount where type = D"), BankFile());
        Assert.Equal("parse.check_failed", r.Issue!.Code);
        Assert.Contains("where 'type' is 'D'", r.Issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NoSections_GivesOneRecordOrAList()
    {
        const string layout = """
            account = 1-6
            name    = 7-16
            amount  = 17-24 | number
            """;
        var single = Data(Run(Config(layout, recordTypeAt: ""), "ACC001Maria     00012.50\n"));
        Assert.Equal("Maria", (string)single["name"]!);
        Assert.Equal(12.50m, (decimal)single["amount"]!);

        var two = "ACC001Maria     00012.50\nACC002Nikos     -0000007\n";
        Assert.Equal("parse.not_single", Run(Config(layout, recordTypeAt: ""), two).Issue!.Code);
        var all = Run(Config(layout, recordTypeAt: "", records: "all"), two);
        Assert.Equal(2, all.Records);
        Assert.Equal(-7m, (decimal)Data(all)["rows"]![1]!["amount"]!);
    }

    [Fact]
    public void LeadingAndTrailingSpaces_AreKept_ShortLinesArePadded_BlankLinesAtTheEndsDropped()
    {
        const string layout = """
            code = 1-3
            name = 4-13 | text keep
            note = 14-20
            """;
        var r = Run(Config(layout, recordTypeAt: "", records: "all"), "\r\n   Maria     x\r\nABCNikos\r\n\r\n");
        var rows = Data(r)["rows"]!.AsArray();
        Assert.Equal("", (string)rows[0]!["code"]!);
        Assert.Equal("Maria     ", (string)rows[0]!["name"]!);
        Assert.Equal("x", (string)rows[0]!["note"]!);
        Assert.Equal("Nikos     ", (string)rows[1]!["name"]!);
        Assert.Equal("", (string)rows[1]!["note"]!);
    }

    [Theory]
    [InlineData("000001234", 2, "12.34")]
    [InlineData("+00001234", 2, "12.34")]
    [InlineData("00001234-", 2, "-12.34")]
    [InlineData("     1234", 0, "1234")]
    [InlineData("      5", 3, "0.005")]
    [InlineData("  12.5  ", 0, "12.5")]
    public void Numbers_SignsAndImpliedDecimals(string field, int decimals, string expected)
    {
        var layout = $"v = 1-{field.Length} | number {decimals}";
        var value = Data(Run(Config(layout, recordTypeAt: ""), field + "|"))["v"]!;
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), (decimal)value);
    }

    [Fact]
    public void Number_Blank_IsNull_AndADecimalPointWithImpliedDecimals_IsRefused()
    {
        Assert.Null(Data(Run(Config("v = 1-5 | number 2\nx = 6", recordTypeAt: ""), "     X"))["v"]);
        var r = Run(Config("v = 1-5 | number 2", recordTypeAt: ""), "12.34");
        Assert.Equal("parse.fixed_value", r.Issue!.Code);
        Assert.Equal("Line 1, field 'v' (positions 1–5) isn't a number of digits (its decimals are implied).", r.Issue.Message);
    }

    [Theory]
    [InlineData("00012D", "1.24")]
    [InlineData("00012M", "-1.24")]
    [InlineData("00012{", "1.20")]
    [InlineData("00012}", "-1.20")]
    [InlineData("000124", "1.24")]
    [InlineData("00012I", "1.29")]
    [InlineData("00012R", "-1.29")]
    public void Zoned_LastCharacterCarriesTheSign(string field, string expected)
    {
        var value = Data(Run(Config("v = 1-6 | zoned 2", recordTypeAt: ""), field))["v"]!;
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), (decimal)value);
    }

    [Fact]
    public void Zoned_BadSignCharacter_IsRefused()
    {
        Assert.Equal("parse.fixed_value", Run(Config("v = 1-6 | zoned 2", recordTypeAt: ""), "00012Z").Issue!.Code);
    }

    [Theory]
    [InlineData("yyyyMMdd", "20261224", "2026-12-24")]
    [InlineData("ddMMyyyy", "24122026", "2026-12-24")]
    [InlineData("MMddyyyy", "12242026", "2026-12-24")]
    [InlineData("yyMMdd", "261224", "2026-12-24")]
    [InlineData("ddMMyy", "241275", "1975-12-24")]
    [InlineData("yyMMdd", "691231", "2069-12-31")]
    [InlineData("yyMMdd", "700101", "1970-01-01")]
    [InlineData("yyyy-MM-dd", "2026-12-24", "2026-12-24")]
    [InlineData("dd/MM/yyyy", "24/12/2026", "2026-12-24")]
    [InlineData("dd.MM.yyyy", "24.12.2026", "2026-12-24")]
    public void Dates_EveryPattern(string pattern, string field, string expected)
    {
        var value = Data(Run(Config($"d = 1-{field.Length} | date {pattern}", recordTypeAt: ""), field))["d"]!;
        Assert.Equal(expected, (string)value!);
    }

    [Fact]
    public void Dates_ZerosOrBlank_AreNull_AnImpossibleDate_IsRefused()
    {
        var layout = "d = 1-8 | date yyyyMMdd\nx = 9";
        Assert.Null(Data(Run(Config(layout, recordTypeAt: ""), "00000000X"))["d"]);
        Assert.Null(Data(Run(Config(layout, recordTypeAt: ""), "        X"))["d"]);
        var r = Run(Config(layout, recordTypeAt: ""), "20260230X");
        Assert.Equal("parse.fixed_value", r.Issue!.Code);
        Assert.Contains("isn't a date written yyyyMMdd", r.Issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("20260230", r.Issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordLength_CutsAFileWithoutLineBreaks()
    {
        var config = Config("[A = items[]]\nv = 2-4 | number", recordTypeAt: "1", recordLength: "4");
        var r = Run(config, "A001A002A003\n");
        Assert.Equal(3, Data(r)["items"]!.AsArray().Count);

        var bad = Run(config, "A001A00");
        Assert.Equal("parse.record_length", bad.Issue!.Code);
    }

    [Fact]
    public void Records_UnknownCode_MissingOrRepeatedSingle_AndTrailerFirst()
    {
        var unknown = Run(Config(BankLayout), "H20261224SYNB\nX\nT00000000000000000000000000000000000000");
        Assert.Equal("parse.unknown_record", unknown.Issue!.Code);
        Assert.StartsWith("Line 2:", unknown.Issue.Message, StringComparison.Ordinal);

        var noTrailer = Run(Config(BankLayout), "H20261224SYNB\n");
        Assert.Equal("parse.record_count", noTrailer.Issue!.Code);
        Assert.Contains("one 'trailer' record (code T); it has 0", noTrailer.Issue.Message, StringComparison.Ordinal);

        var lines = BankFile().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var trailerFirst = Run(Config(BankLayout, BankChecks), string.Join("\n", lines[3], lines[0], lines[1], lines[2]));
        Assert.Equal(2, Data(trailerFirst)["rows"]!.AsArray().Count);
    }

    [Fact]
    public void TooManyRecords_AreRefused()
    {
        var file = string.Concat(Enumerable.Repeat("D1\n", RecordParser.MaxCsvRows + 1));
        Assert.Equal("parse.too_large", Run(Config("[D = rows[]]\nv = 2"), file).Issue!.Code);
    }

    [Fact]
    public void CodePages_FromAnInputsBase64_AndFromText()
    {
        var layout = "[D = rows[]]\nname = 2-6";
        var bytes = CodePagesEncodingProvider.Instance.GetEncoding(1253)!.GetBytes("DΑλφα\r\n");
        var r = Run(Config(layout, encoding: "windows-1253"), Convert.ToBase64String(bytes), FlatTextFile.Base64);
        Assert.Equal("Αλφα", (string)Data(r)["rows"]![0]!["name"]!);

        // The same file sent as base64 but parsed as UTF-8: the author is told to choose its code page.
        var utf8 = Run(Config(layout), Convert.ToBase64String(bytes), FlatTextFile.Base64);
        Assert.Equal("parse.encoding", utf8.Issue!.Code);

        // An ASCII file an input sent as text reads the same whichever single-byte code page the author chose.
        Assert.Equal("Beta", (string)Data(Run(Config(layout, encoding: "windows-1253"), "DBeta\n", FlatTextFile.Utf8))["rows"]![0]!["name"]!);
    }

    [Fact]
    public void Ebcdic_IsReadFromBytes()
    {
        var bytes = CodePagesEncodingProvider.Instance.GetEncoding(37)!.GetBytes("D12345");
        var r = Run(Config("[D = rows[]]\nv = 2-6 | number 2", recordLength: "6", encoding: "ibm037"), Convert.ToBase64String(bytes), FlatTextFile.Base64);
        Assert.Equal(123.45m, (decimal)Data(r)["rows"]![0]!["v"]!);

        var greek = CodePagesEncodingProvider.Instance.GetEncoding(875)!.GetBytes("DΑΒΓ");
        var g = Run(Config("[D = rows[]]\nv = 2-4", recordLength: "4", encoding: "ibm875"), Convert.ToBase64String(greek), FlatTextFile.Base64);
        Assert.Equal("ΑΒΓ", (string)Data(g)["rows"]![0]!["v"]!);
    }

    [Theory]
    [InlineData("", "1", "layout", "Type the layout")]
    [InlineData("v = 5-3", "", "layout", "Layout line 1: the positions of 'v'")]
    [InlineData("v = 1-4 | money", "", "layout", "Layout line 1: 'money' isn't a type")]
    [InlineData("v = 1-4 | date yyyy", "", "layout", "date pattern")]
    [InlineData("v = 1-4 | number 12", "", "layout", "implied decimals")]
    [InlineData("v = 1-4\nv = 5-6", "", "layout", "Layout line 2: the field 'v' is named twice")]
    [InlineData("1v = 1-4", "", "layout", "a field name")]
    [InlineData("[H = header]\nv = 1-4", "", "recordTypeAt", "give the position of the record code")]
    [InlineData("v = 1-4", "1", "recordTypeAt", "needs sections")]
    [InlineData("[HD = header]\nv = 1-4", "1", "layout", "isn't 1 character long")]
    [InlineData("[H = header]\nv = 1\n[H = other]\nw = 2", "1", "layout", "Layout line 3: the record code 'H' has a section already")]
    [InlineData("[H = header]\n[D = rows[]]\nv = 2", "1", "layout", "The section 'header' has no fields")]
    [InlineData("v = 1\n[H = header]\nw = 2", "1", "layout", "fields come before the first section heading")]
    [InlineData("[H header]\nv = 1", "1", "layout", "a section heading is written")]
    public void Layout_Problems_NameTheLine(string layout, string recordTypeAt, string field, string message)
    {
        var problems = Check(Config(layout, recordTypeAt: recordTypeAt));
        var problem = Assert.Single(problems);
        Assert.Equal(field, problem.Field);
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
        Assert.Equal("parse.layout", Run(Config(layout, recordTypeAt: recordTypeAt), "H1234").Issue!.Code);
    }

    [Theory]
    [InlineData("trailer.count = count header", "must be a list section")]
    [InlineData("rows.amount = count rows", "must be a single-record section")]
    [InlineData("trailer.count = sum rows.account", "sum needs a number or zoned field")]
    [InlineData("trailer.count = count rows.amount", "count takes the list only")]
    [InlineData("trailer.count = count rows where amount = 1", "where needs a text field")]
    [InlineData("trailer.count == count rows", "Check line 1: write")]
    public void Check_Problems(string checks, string message)
    {
        var problem = Assert.Single(Check(Config(BankLayout, checks)));
        Assert.Equal("checks", problem.Field);
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Checks_WithoutSections_AndRecordsAll_WithSections_AreRefused()
    {
        Assert.Equal("checks", Assert.Single(Check(Config("v = 1", "a.b = count c", recordTypeAt: ""))).Field);
        Assert.Equal("records", Assert.Single(Check(Config(BankLayout, records: "all"))).Field);
        Assert.Equal("recordLength", Assert.Single(Check(Config("v = 1", recordTypeAt: "", recordLength: "0"))).Field);
        Assert.Equal("layout", Assert.Single(Check(Config("v = 1-9", recordTypeAt: "", recordLength: "5"))).Field);
    }

    [Fact]
    public void TheBankLayout_HasNoProblems()
    {
        Assert.Empty(Check(Config(BankLayout, BankChecks)));
    }

    [Fact]
    public void TheSampleFile_ParsesWithTheLayoutOfTheSampleDoc()
    {
        // tests/fixtures/uploads/standing-orders.dat with the layout and checks of docs/samples/fixed-width-standing-orders.md.
        var content = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "uploads", "standing-orders.dat"));
        var data = Data(Run(Config(BankLayout, BankChecks), content));
        Assert.Equal(3, data["rows"]!.AsArray().Count);
        Assert.Equal(160.75m, (decimal)data["trailer"]!["total"]!);
    }

    [Fact]
    public void Auto_NeverChoosesFixedWidth()
    {
        var config = new JsonObject { ["source"] = "content", ["format"] = "auto", ["encoding"] = "utf-8" };
        var r = RecordParser.Parse(JsonSerializer.SerializeToElement(config), JsonSerializer.SerializeToElement(new JsonObject { ["content"] = "a\n1" }));
        Assert.Equal("csv", r.Format);
    }
}
