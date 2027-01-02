using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Executions;

/// <summary>EDIFACT files in the Parse step (ADR 0100). Synthetic data only.</summary>
public sealed class RecordParserEdiTests
{
    /// <summary>The layout of docs/samples/edifact-invoice.md.</summary>
    private const string InvoiceLayout = """
        number   = BGM 2              | text required
        date     = DTM(1.1=137) 1.2   | date by-code
        currency = CUX(1.1=2) 1.2
        total    = MOA(1.1=77) 1.2    | number required

        [NAD(1=BY) = buyer required until CUX]
        id   = NAD 2.1
        name = NAD 4.1

        [NAD(1=SU) = supplier until CUX]
        id   = NAD 2.1
        name = NAD 4.1

        [LIN = lines[] required until UNS]
        item        = LIN 3.1
        description = IMD 3.4
        quantity    = QTY(1.1=47) 1.2   | number
        amount      = MOA(1.1=203) 1.2  | number
        """;

    private static JsonObject Config(string layout, string records = "one", string versions = "", string encoding = "from-file", string test = "refuse", string message = "INVOIC") => new()
    {
        ["source"] = "content",
        ["format"] = "edi",
        ["encoding"] = "utf-8",
        ["records"] = records,
        ["listField"] = "invoices",
        ["ediMessage"] = message,
        ["ediVersions"] = versions,
        ["ediLayout"] = layout,
        ["ediEncoding"] = encoding,
        ["ediTest"] = test,
    };

    private static ParseResult Run(JsonObject config, string content, string? sentAs = null)
    {
        var data = new JsonObject { ["content"] = content };
        if (sentAs is not null)
        {
            data[FlatTextFile.EncodingField] = sentAs;
        }

        return RecordParser.Parse(JsonSerializer.SerializeToElement(config), JsonSerializer.SerializeToElement(data));
    }

    private static ParseResult Run(JsonObject config, byte[] bytes) =>
        RecordParser.Parse(JsonSerializer.SerializeToElement(config), JsonSerializer.SerializeToElement(FlatTextFile.Fields(bytes)));

    private static JsonNode Data(ParseResult r)
    {
        Assert.True(r.Data is not null, r.Issue?.Code + ": " + r.Issue?.Message);
        return JsonNode.Parse(r.Data!.Value.GetRawText())!;
    }

    private static ParseIssue Issue(ParseResult r)
    {
        Assert.Null(r.Data);
        return r.Issue!;
    }

    private static string? LayoutProblem(JsonObject config) =>
        RecordParser.CheckEdiLayout(JsonSerializer.SerializeToElement(config)) is [var p] ? $"{p.Field}: {p.Message}" : null;

    private static string Message(string body, string reference = "1", string type = "INVOIC:D:96A:UN") =>
        $"UNH+{reference}+{type}'{body}UNT+{body.Count(c => c == '\'') - body.Split("?'").Length + 1 + 2}+{reference}'";

    /// <summary>An interchange around the messages with the right counts.</summary>
    private static string File(params string[] messages) =>
        $"UNB+UNOC:3+S1:14+R1:14+270102:0930+REF1'{string.Concat(messages)}UNZ+{messages.Length}+REF1'";

    private static JsonNode Read(string layout, string body) => Data(Run(Config(layout), File(Message(body))));

    private static ParseIssue Refused(string layout, string body) => Issue(Run(Config(layout), File(Message(body))));

    private static string Sample() => System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "uploads", "invoice.edi"));

    [Fact]
    public void The_sample_invoice_reads_as_the_ADR_shows()
    {
        var result = Run(Config(InvoiceLayout, versions: "D:01B, D:96A"), Encoding.UTF8.GetBytes(Sample()));
        var expected = JsonNode.Parse("""
            { "interchange": { "standard": "edifact", "sender": "SUPPLIER1", "senderQualifier": "ZZZ", "receiver": "BUYER1", "receiverQualifier": "ZZZ",
                "createdAt": "2027-01-02T09:30", "reference": "000123", "test": false, "ackRequested": false, "key": "edifact|SUPPLIER1|BUYER1|000123" },
              "message": { "type": "INVOIC", "version": "D:96A", "reference": "1" },
              "number": "INV-1001", "date": "2027-01-02", "currency": "EUR", "total": 202.30,
              "buyer": { "id": "B-100", "name": "Example Buyer Ltd" }, "supplier": { "id": "S-200", "name": "Example Supplier Ltd" },
              "lines": [ { "item": "ITEM-1", "description": "Paper A4", "quantity": 10, "amount": 50.00 },
                         { "item": "ITEM-2", "description": "Toner", "quantity": 2, "amount": 120.00 } ] }
            """);
        Assert.True(JsonNode.DeepEquals(expected, Data(result)), result.Data!.Value.GetRawText());
        Assert.Equal(("edi", "edifact", 1, 19), (result.Format, result.Edi!.Standard, result.Edi.Messages, result.Edi.Segments));
        Assert.Equal(new Dictionary<string, int> { ["UNS"] = 1 }, result.Edi.Unread);
    }

    [Fact]
    public void Every_message_becomes_an_item_of_the_list_and_one_record_needs_one_message()
    {
        var file = File(Message("BGM+380+A'"), Message("BGM+380+B'", "2"));
        var result = Run(Config("number = BGM 2", "all"), file);
        var data = Data(result);
        Assert.Equal(2, result.Records);
        Assert.Equal("REF1", (string?)data["interchange"]!["reference"]);
        Assert.Equal(["A", "B"], data["invoices"]!.AsArray().Select(i => (string?)i!["number"]));
        Assert.Equal("2", (string?)data["invoices"]![1]!["message"]!["reference"]);
        Assert.Equal("parse.not_single", Issue(Run(Config("number = BGM 2"), file)).Code);
    }

    [Fact]
    public void Separators_come_from_UNA_and_the_release_character_is_honoured()
    {
        Assert.Equal("O'Neil + Co: 5?", (string?)Read("t = FTX 1", "FTX+O?'Neil ?+ Co?: 5?? '")["t"]);
        var own = "UNA;*,! ~\r\nUNB*UNOC;3*S1*R1*270102;0930*REF1~\r\nUNH*1*INVOIC;D;96A~\r\nFTX*a!~b;c'd~\r\nUNT*3*1~\r\nUNZ*1*REF1~\r\n\u001A";
        var data = Data(Run(Config("x = FTX 1.1\ny = FTX 1.2"), own));
        Assert.Equal(("a~b", "c'd"), ((string?)data["x"], (string?)data["y"]));
    }

    [Theory]
    [InlineData("UNA::.? 'UNB:UNOC:3'")] // the same character twice
    [InlineData("UNA:+.?")] // cut off
    [InlineData("UNAA+.? 'UNB+UNOCA3'")] // a letter
    [InlineData("UNB\u001DUNOB\u001F1\u001C")] // own separators without UNA
    public void Separators_that_cannot_be_used_are_refused(string file) =>
        Assert.Equal("parse.edi_separators", Issue(Run(Config("a = BGM 1"), file)).Code);

    [Fact]
    public void The_repetition_separator_works_in_syntax_4_only()
    {
        const string V4 = "UNB+UNOC:4+S1+R1+20270102:0930+REF1'UNH+1+INVOIC:D:96A'FTX+a*b'UNT+3+1'UNZ+1+REF1'";
        Assert.Equal(["a", "b"], Data(Run(Config("t[] = FTX 1"), V4))["t"]!.AsArray().Select(v => (string?)v));
        Assert.Equal("2027-01-02T09:30", (string?)Data(Run(Config("t[] = FTX 1"), V4))["interchange"]!["createdAt"]);
        Assert.Equal("parse.edi_ambiguous", Issue(Run(Config("t = FTX 1"), V4)).Code);
        Assert.Equal("a*b", (string?)Read("t = FTX 1", "FTX+a*b'")["t"]);
    }

    [Theory]
    [InlineData("UNT+17+1'", "UNT+18+1'", "Segment 18 (UNT): the segment count doesn't match.")]
    [InlineData("UNT+17+1'", "UNT+17+2'", "Segment 18 (UNT): the reference doesn't match the one in its header.")]
    [InlineData("UNT+17+1'", "", "Segment 18 (UNZ): the message before it has no UNT.")]
    [InlineData("UNZ+1+000123'", "UNZ+2+000123'", "Segment 19 (UNZ): the message count doesn't match.")]
    [InlineData("UNZ+1+000123'", "UNZ+1+000124'", "Segment 19 (UNZ): the reference doesn't match the one in its header.")]
    [InlineData("UNZ+1+000123'", "", "Segment 18 (UNT): the file ends before the UNZ.")]
    [InlineData("QTY+47:2'", "", "Segment 17 (UNT): the segment count doesn't match.")]
    [InlineData("UNZ+1+000123'", "UNZ+1+000123", "The file ends inside segment 19; it may be cut off.")]
    [InlineData("UNZ+1+000123'", "UNZ+1+000123'rest", "Segment 19 (UNZ): there is more content after the end of the interchange.")]
    [InlineData("UNZ+1+000123'", "BGM+1'UNZ+1+000123'", "Segment 19 (BGM): it isn't expected here.")]
    public void A_damaged_envelope_fails_the_file(string found, string replacement, string message)
    {
        var issue = Issue(Run(Config(InvoiceLayout), Sample().Replace(found, replacement, StringComparison.Ordinal)));
        Assert.Equal(("parse.edi_envelope", message), (issue.Code, issue.Message));
    }

    [Fact]
    public void Groups_are_counted_and_checked()
    {
        static string Grouped(string une, string unz) => $"UNB+UNOC:3+S1+R1+270102:0930+REF1'UNG+INVOIC+S1+R1+270102:0930+G7+UN+D:96A'{Message("BGM+1+A'")}{Message("BGM+1+B'", "2")}{une}{unz}";
        Assert.Equal(2, Data(Run(Config("n = BGM 2", "all"), Grouped("UNE+2+G7'", "UNZ+1+REF1'")))["invoices"]!.AsArray().Count);
        foreach (var (une, unz) in new[] { ("UNE+1+G7'", "UNZ+1+REF1'"), ("UNE+2+G8'", "UNZ+1+REF1'"), ("UNE+2+G7'", "UNZ+2+REF1'"), ("", "UNZ+1+REF1'"), ("UNE+2+G7'" + Message("BGM+1+C'", "3"), "UNZ+1+REF1'") })
        {
            Assert.Equal("parse.edi_envelope", Issue(Run(Config("n = BGM 2", "all"), Grouped(une, unz))).Code);
        }
    }

    [Fact]
    public void Files_this_step_does_not_read_are_refused_with_their_reason()
    {
        string Code(string file) => Issue(Run(Config("n = BGM 2"), file)).Code;
        var good = File(Message("BGM+380+A'"));
        Assert.Equal("parse.edi_several_interchanges", Code(good + "\r\nUNA:+.? '" + good));
        Assert.Equal("parse.edi_several_interchanges", Code(good + good));
        Assert.Equal("parse.edi_not_edi", Code("number,total"));
        Assert.Equal("parse.edi_unsupported", Code("ISA*00*          *00*"));
        Assert.Equal("parse.edi_unsupported", Code("UIB+UNOA:4'"));
        Assert.Equal("parse.edi_unsupported", Code(good.Replace("UNH+1", "USH+1'UNH+1", StringComparison.Ordinal)));
        Assert.Equal("parse.edi_unsupported", Code(good.Replace("BGM", "UNO+1'BGM", StringComparison.Ordinal)));
        Assert.Equal("parse.edi_envelope", Code("UNB+UNOC:3+S1+R1+270102:0930+REF1'UNZ+0+REF1'"));
        Assert.Equal("parse.edi_invalid", Code(File(Message("bgm+1'"))));
        Assert.Equal("parse.edi_invalid", Code(File(Message("FTX+a\r\nb'"))));
        Assert.Equal("parse.edi_value", Code(good.Replace("270102", "271302", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_message_type_and_version_must_be_the_ones_the_step_reads()
    {
        var file = File(Message("BGM+380+A'"), Message("BGM+220+B'", "2", "ORDERS:D:96A:UN"));
        var issue = Issue(Run(Config("n = BGM 2", "all"), file));
        Assert.Equal(("parse.edi_message", "Segment 5 (UNH): the message isn't of the type INVOIC this step reads."), (issue.Code, issue.Message));
        Assert.Equal("parse.edi_message", Issue(Run(Config("n = BGM 2", versions: "D:01B"), File(Message("BGM+380+A'")))).Code);
    }

    [Fact]
    public void Test_files_are_refused_unless_accepted()
    {
        var file = File(Message("BGM+380+A'")).Replace("+REF1'UNH", "+REF1++++1++1'UNH", StringComparison.Ordinal);
        Assert.Equal("parse.edi_test", Issue(Run(Config("n = BGM 2"), file)).Code);
        var interchange = Data(Run(Config("n = BGM 2", test: "accept"), file))["interchange"]!;
        Assert.True((bool)interchange["test"]!);
        Assert.True((bool)interchange["ackRequested"]!);
    }

    [Fact]
    public void A_group_ends_at_until_at_a_group_beside_it_and_at_the_end_of_the_one_around_it()
    {
        const string Layout = """
            total = MOA(1.1=77) 1.2 | number
            [LIN = lines[] until UNS]
            item = LIN 1
            amount = MOA(1.1=203) 1.2 | number
            [ALC = lines.charges[]]
            kind = ALC 1
            amount = MOA(1.1=8) 1.2 | number
            [TAX = taxes[]]
            rate = TAX 1 | number
            """;
        var data = Read(Layout, "LIN+1'MOA+203:5'ALC+C'MOA+8:1'ALC+A'MOA+8:2'LIN+2'MOA+203:6'UNS+S'MOA+77:14'TAX+19'");
        Assert.Equal(
            """{"total":14,"lines":[{"item":"1","amount":5,"charges":[{"kind":"C","amount":1},{"kind":"A","amount":2}]},{"item":"2","amount":6,"charges":[]}],"taxes":[{"rate":19}]}""",
            new JsonObject { ["total"] = data["total"]!.DeepClone(), ["lines"] = data["lines"]!.DeepClone(), ["taxes"] = data["taxes"]!.DeepClone() }.ToJsonString());
    }

    [Fact]
    public void A_party_the_layout_does_not_name_is_skipped_with_its_details()
    {
        const string Layout = "[NAD(1=BY) = buyer until CUX]\nid = NAD 2\nvat = RFF(1.1=VA) 1.2\n[NAD(1=SU) = supplier]\nid = NAD 2";
        var result = Run(Config(Layout + "\n"), File(Message("NAD+BY+B1'RFF+VA:V1'NAD+DP+D1'RFF+VA:V2'CTA+IC'NAD+SU+S1'")));
        var data = Data(result);
        Assert.Equal(("B1", "V1", "S1"), ((string?)data["buyer"]!["id"], (string?)data["buyer"]!["vat"], (string?)data["supplier"]!["id"]));
        Assert.Equal(new Dictionary<string, int> { ["CTA"] = 1, ["NAD"] = 1, ["RFF"] = 1 }, result.Edi!.Unread);
    }

    [Fact]
    public void A_section_without_a_condition_takes_what_the_ones_before_it_left()
    {
        var data = Read("[NAD(1=BY) = buyer]\nid = NAD 2\n[NAD = others[]]\nrole = NAD 1", "NAD+DP+D1'NAD+BY+B1'NAD+SU+S1'");
        Assert.Equal("B1", (string?)data["buyer"]!["id"]);
        Assert.Equal(["DP", "SU"], data["others"]!.AsArray().Select(o => (string?)o!["role"]));
    }

    [Fact]
    public void Nothing_is_guessed_when_several_values_match_or_one_is_missing()
    {
        Assert.Equal(("parse.edi_ambiguous", "Segment 4 (FTX): more than one segment matches the field 't'. Add a condition, or write t[] to read them all."),
            (Refused("t = FTX 1", "FTX+a'FTX+b'").Code, Refused("t = FTX 1", "FTX+a'FTX+b'").Message));
        Assert.Equal(["a", "b"], Read("t[] = FTX 1", "FTX+a'FTX+'FTX+b'")["t"]!.AsArray().Select(v => (string?)v));
        Assert.Null(Read("t = FTX 9.9", "FTX+a'")["t"]);
        Assert.Equal("parse.edi_required", Refused("t = FTX 1 | required", "BGM+a'").Code);
        Assert.Equal("parse.edi_required", Refused("t[] = FTX 1 | text required", "FTX'").Code);
        Assert.Equal("parse.edi_count", Refused("[NAD(1=BY) = buyer]\nid = NAD 2", "NAD+BY+1'NAD+BY+2'").Code);
        Assert.Equal("parse.edi_count", Refused("[NAD(1=BY) = buyer required]\nid = NAD 2", "NAD+SU+1'").Code);
        Assert.Equal("parse.edi_count", Refused("[LIN = lines[] required]\nid = LIN 1", "BGM+1'").Code);
        Assert.Null(Read("[NAD(1=BY) = buyer]\nid = NAD 2", "BGM+1'")["buyer"]);
    }

    [Theory]
    [InlineData("number", "-12,50", "-12.50")]
    [InlineData("number", "0012.5", "12.5")]
    [InlineData("number 2", "20230", "202.30")]
    [InlineData("number 2", "-5", "-0.05")]
    [InlineData("date yyyyMMdd", "20270228", "\"2027-02-28\"")]
    [InlineData("date yyMMdd", "700101", "\"1970-01-01\"")]
    [InlineData("date yyyyMMdd", "00000000", "null")]
    [InlineData("date by-code", "270102:101", "\"2027-01-02\"")]
    [InlineData("date by-code", "20270102:102", "\"2027-01-02\"")]
    [InlineData("date by-code", "202701020930:203", "\"2027-01-02T09:30\"")]
    [InlineData("date by-code", "20270102093015:204", "\"2027-01-02T09:30:15\"")]
    public void Values_are_read_by_their_type(string type, string raw, string json) =>
        Assert.Equal(json, Read($"v = ABC 1.1 | {type}", $"ABC+{raw}'")["v"]?.ToJsonString() ?? "null");

    [Theory]
    [InlineData("number", "1.234,50")]
    [InlineData("number", "?+7654")]
    [InlineData("number", "76x54")]
    [InlineData("number", "76543210987654321098765432109")]
    [InlineData("number 2", "765.4")]
    [InlineData("date yyyyMMdd", "20270230")]
    [InlineData("date by-code", "20270230:102")]
    [InlineData("date by-code", "202753:616")]
    [InlineData("date by-code", "20270102")]
    public void A_value_its_type_cannot_read_fails_without_being_shown(string type, string raw)
    {
        var issue = Refused($"v = ABC 1.1 | {type}", $"ABC+{raw}'");
        Assert.Equal("parse.edi_value", issue.Code);
        Assert.StartsWith("Segment 3 (ABC), field 'v' ", issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(raw.Split(':')[0], issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_character_set_is_the_one_the_file_states()
    {
        static byte[] Bytes(string set, string text, int codePage) => CodePagesEncodingProvider.Instance.GetEncoding(codePage) is { } e
            ? e.GetBytes(File(Message($"FTX+{text}'")).Replace("UNOC", set, StringComparison.Ordinal))
            : Encoding.GetEncoding(codePage).GetBytes(File(Message($"FTX+{text}'")).Replace("UNOC", set, StringComparison.Ordinal));
        string? Text(byte[] bytes, string encoding = "from-file") => (string?)Data(Run(Config("t = FTX 1", encoding: encoding), bytes))["t"];
        ParseIssue Problem(byte[] bytes, string encoding = "from-file") => Issue(Run(Config("t = FTX 1", encoding: encoding), bytes));

        Assert.Equal("Café", Text(Bytes("UNOC", "Café", 28591)));
        Assert.Equal("Μαρία", Text(Bytes("UNOF", "Μαρία", 28597)));
        Assert.Equal("Μαρία €", Text(Bytes("UNOY", "Μαρία €", 65001)));
        Assert.Equal("Anna", Text(Bytes("UNOA", "Anna", 20127)));
        Assert.Equal("Μαρία", Text(Bytes("UNOA", "Μαρία", 1253), "windows-1253")); // the sender states the wrong set

        Assert.Equal("parse.encoding", Problem(Bytes("UNOA", "Μαρία", 1253)).Code);
        Assert.Equal("parse.encoding", Problem(Bytes("UNOA", "Μαρία", 65001)).Code);
        Assert.Equal("parse.encoding", Problem(Bytes("UNOC", "5 €", 1253)).Code); // 0x80 is no letter in ISO 8859-1
        Assert.Equal("parse.encoding", Problem(Bytes("UNOE", "x", 20127)).Code);
        Assert.Equal("parse.encoding", Problem(Bytes("UNOC", "Café", 28591), "utf-8").Code);
        Assert.Equal("parse.edi_unsupported", Problem("ISA*00*"u8.ToArray()).Code);
        Assert.Equal("parse.edi_not_edi", Problem("a,b"u8.ToArray()).Code);
    }

    [Theory]
    [InlineData("", "ediLayout: Type the layout")]
    [InlineData("a", "ediLayout: Layout line 1: write a field as")]
    [InlineData("a = BGM 0", "ediLayout: Layout line 1: write a field as")]
    [InlineData("a = BGM 1 | money", "ediLayout: Layout line 1: the type must be")]
    [InlineData("a = BGM 1 |", "ediLayout: Layout line 1: a type must follow")]
    [InlineData("a = DTM 1 | date yy", "ediLayout: Layout line 1: a date needs by-code")]
    [InlineData("a = DTM(137) 1", "ediLayout: Layout line 1: write a condition as")]
    [InlineData("a = BGM 1\na = BGM 2", "ediLayout: Layout line 2: 'a' is used more than once")]
    [InlineData("message = BGM 1", "ediLayout: Layout line 1: 'message' is a name Verso fills in")]
    [InlineData("a = UNH 1", "ediLayout: Layout line 1: UNH belongs to the envelope")]
    [InlineData("[LIN = lines[]", "ediLayout: Layout line 1: write a section as")]
    [InlineData("[LIN = lines[]]", "ediLayout: Layout line 1: section 'lines' has no fields")]
    [InlineData("[LIN = lines[] until LIN]\na = LIN 1", "ediLayout: Layout line 1: every LIN starts")]
    [InlineData("[ALC = lines.charges[]]\na = ALC 1", "ediLayout: Layout line 1: the section around 'lines.charges'")]
    [InlineData("[LIN = a[]]\nx = LIN 1\n[ALC = a.b[]]\nx = ALC 1\n[TAX = a.b.c[]]\nx = TAX 1\n[MOA = a.b.c.d[]]\nx = MOA 1", "ediLayout: Layout line 7: sections go at most 3")]
    [InlineData("[NAD = a[]]\nx = NAD 1\n[NAD(1=BY) = b]\nx = NAD 1", "ediLayout: Layout line 3: an earlier section already takes every such NAD")]
    [InlineData("t = MOA 1\n[MOA = m[]]\nx = MOA 1", "ediLayout: Layout line 1: MOA starts the section 'm'")]
    [InlineData("[LIN = lines[] until UNS]\nx = UNS 1", "ediLayout: Layout line 2: UNS ends the section 'lines'")]
    public void A_bad_layout_is_named_by_its_line(string layout, string problem)
    {
        Assert.StartsWith(problem, LayoutProblem(Config(layout)), StringComparison.Ordinal);
        Assert.Equal("parse.layout", Issue(Run(Config(layout), Sample())).Code);
    }

    [Fact]
    public void Limits_and_the_other_settings_are_checked()
    {
        Assert.Null(LayoutProblem(Config("# note\n\n" + InvoiceLayout)));
        Assert.StartsWith("ediMessage: Type", LayoutProblem(Config("a = BGM 1", message: "")), StringComparison.Ordinal);
        Assert.Contains("X12", LayoutProblem(Config("a = BGM 1", message: "810")), StringComparison.Ordinal);
        Assert.StartsWith("ediVersions:", LayoutProblem(Config("a = BGM 1", versions: "96A")), StringComparison.Ordinal);
        var list = Config("a = BGM 1", "all");
        list["listField"] = "interchange";
        Assert.StartsWith("listField:", LayoutProblem(list), StringComparison.Ordinal);
        Assert.Contains("100 fields", LayoutProblem(Config(string.Join('\n', Enumerable.Range(1, 101).Select(i => $"f{i} = BGM 1")))), StringComparison.Ordinal);
        Assert.Contains("20 sections", LayoutProblem(Config(string.Join('\n', Enumerable.Range(1, 21).Select(i => $"[A{i:00} = s{i}]\nx = A{i:00} 1")))), StringComparison.Ordinal);
    }

    [Fact]
    public void Too_many_messages_or_too_much_data_is_refused()
    {
        var many = Enumerable.Range(1, RecordParser.MaxEdiMessages + 1).Select(i => $"UNH+{i}+INVOIC:D:96A'UNT+2+{i}'").ToArray();
        Assert.Equal("parse.too_large", Issue(Run(Config("n = BGM 2", "all"), File(many))).Code);
        // Short segments and long field names: the file fits the limit, the data read from it wouldn't.
        var name = new string('n', 60);
        var lines = string.Concat(Enumerable.Repeat("LIN+1'", 12_000));
        Assert.Equal("parse.too_large", Issue(Run(Config($"[LIN = lines[]]\n{name}a = LIN 1\n{name}b = LIN 2"), File(Message(lines)))).Code);
    }

    [Fact]
    public void Damaged_input_ends_in_a_problem_and_never_in_an_exception()
    {
        var random = new Random(100);
        var config = Config(InvoiceLayout);
        var sample = Sample();
        for (var i = 0; i < 3_000; i++)
        {
            var text = new StringBuilder(sample);
            for (var n = random.Next(1, 4); n > 0; n--)
            {
                var at = random.Next(text.Length);
                switch (random.Next(3))
                {
                    case 0:
                        text.Remove(at, Math.Min(random.Next(1, 30), text.Length - at));
                        break;
                    case 1:
                        text.Insert(at, "'+:?*\r U9é"[random.Next(10)]);
                        break;
                    default:
                        text[at] = "'+:?*\r U9é"[random.Next(10)];
                        break;
                }

                if (text.Length == 0)
                {
                    text.Append('x');
                }
            }

            var result = Run(config, Encoding.Latin1.GetBytes(text.ToString()));
            Assert.True(result.Data is not null ^ result.Issue is not null);
        }
    }

    [Fact]
    public void Auto_detect_never_chooses_edi()
    {
        var config = Config(InvoiceLayout);
        config["format"] = "auto";
        Assert.NotEqual("edi", Run(config, Sample()).Format);
    }
}
