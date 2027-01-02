using System.Text;
using Verso.Application.Uploads;

namespace Verso.UnitTests.Uploads;

public sealed class UploadRulesTests
{
    private static IReadOnlyList<UploadType> All => UploadRules.ParseAccept("PDF, XML, CSV, JSON, TXT, PNG, JPG");
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Check_accepts_pdf_with_header()
    {
        Assert.Null(UploadRules.Check("a.pdf", Utf8("%PDF-1.7 body"), All));
    }

    [Fact]
    public void Check_rejects_pdf_extension_without_header()
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.pdf", Utf8("hello"), All)!.Code);
    }

    [Fact]
    public void Check_rejects_csv_that_starts_with_PDF_header()
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.csv", Utf8("%PDF-1.7 a,b"), All)!.Code);
    }

    [Fact]
    public void Check_rejects_xml_with_invalid_utf8()
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.xml", [0x3C, 0x61, 0xFF, 0xFE, 0x3E], All)!.Code);
    }

    [Fact]
    public void Check_rejects_text_with_NUL_byte()
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.txt", [0x61, 0x00, 0x62], All)!.Code);
    }

    [Fact]
    public void Txt_and_dat_files_may_be_in_a_single_byte_code_page_but_never_another_kind_of_file()
    {
        // ADR 0069: "DΑλφα" in Windows-1253 isn't UTF-8 but is a legacy text file.
        var accepted = UploadRules.ParseAccept("TXT, DAT");
        byte[] greek = [0x44, 0xC1, 0xEB, 0xF6, 0xE1, 0x0D, 0x0A];
        Assert.Null(UploadRules.Check("legacy.txt", greek, accepted));
        Assert.Null(UploadRules.Check("LEGACY.DAT", greek, accepted));
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.dat", [0x61, 0x00, 0x62], accepted)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.dat", Utf8("%PDF-1.7 body"), accepted)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.dat", [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00], accepted)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.txt", [0x49, 0x49, 0x2A, 0x00, 0x08], accepted)!.Code);
        Assert.Equal("upload.type_not_allowed", UploadRules.Check("a.dat", Utf8("x"), All)!.Code); // DAT only when the step accepts it
    }

    [Fact]
    public void An_edi_file_must_start_like_an_edifact_file()
    {
        // ADR 0100: in whatever character set it states.
        var accepted = UploadRules.ParseAccept("EDI");
        Assert.Null(UploadRules.Check("invoice.edi", Utf8("UNA:+.? 'UNB+UNOC:3'"), accepted));
        Assert.Null(UploadRules.Check("INVOICE.EDI", [0x0D, 0x0A, 0x55, 0x4E, 0x42, 0x2B, 0xC1], accepted)); // blank line, UNB+, a letter in a code page
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.edi", Utf8("number,total"), accepted)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.edi", Utf8("ISA*00*"), accepted)!.Code); // X12 isn't read yet
        Assert.Equal("upload.type_not_allowed", UploadRules.Check("a.edi", Utf8("UNB+"), All)!.Code);
    }

    [Fact]
    public void Check_accepts_text_types_and_rejects_malformed_json()
    {
        Assert.Null(UploadRules.Check("a.json", Utf8("""{"a":1}"""), All));
        Assert.Null(UploadRules.Check("a.csv", Utf8("a,b\n1,2"), All));
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.json", Utf8("{not json"), All)!.Code);
    }

    [Fact]
    public void Check_accepts_json_that_starts_with_a_byte_order_mark()
    {
        // Windows tools (Notepad, PowerShell's Out-File) write UTF-8 with EF BB BF in front.
        Assert.Null(UploadRules.Check("a.json", [0xEF, 0xBB, 0xBF, .. Utf8("""{"a":1}""")], All));
        Assert.Null(UploadRules.Check("a.json", [0xEF, 0xBB, 0xBF, .. Utf8(" [1, 2]\r\n")], All));
    }

    [Fact]
    public void Check_rejects_json_with_byte_order_mark_then_invalid_content()
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.json", [0xEF, 0xBB, 0xBF, .. Utf8("{not json")], All)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.json", [0xEF, 0xBB, 0xBF], All)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.json", [0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, .. Utf8("{}")], All)!.Code);
    }

    [Fact]
    public void Check_keeps_byte_order_mark_behaviour_of_xml_csv_and_txt()
    {
        Assert.Null(UploadRules.Check("a.xml", [0xEF, 0xBB, 0xBF, .. Utf8("<a/>")], All));
        Assert.Null(UploadRules.Check("a.csv", [0xEF, 0xBB, 0xBF, .. Utf8("a,b")], All));
        Assert.Null(UploadRules.Check("a.txt", [0xEF, 0xBB, 0xBF, .. Utf8("hello")], All));
    }

    [Theory]
    [InlineData("{\"a\":1} {\"b\":2}")] // two values
    [InlineData("{\"a\":1,}")] // trailing comma
    [InlineData("// comment\n{}")] // comments
    [InlineData("{'a':1}")] // single quotes
    [InlineData("   ")] // nothing but blank space
    [InlineData("[1, 2")] // unfinished
    public void Check_rejects_what_strict_json_does_not_allow(string json)
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.json", Utf8(json), All)!.Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("\r\n {\"nested\": {\"list\": [1, 2.5, true, null, \"\\u00e9\"]}} \n")]
    public void Check_accepts_any_single_json_value(string json)
    {
        Assert.Null(UploadRules.Check("a.json", Utf8(json), All));
    }

    [Fact]
    public void Check_rejects_json_with_invalid_utf8_inside_a_string()
    {
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.json", [.. Utf8("{\"a\":\""), 0xC3, 0x28, .. Utf8("\"}")], All)!.Code);
    }

    [Fact]
    public void Checking_a_5_MB_text_file_allocates_almost_nothing()
    {
        var csv = new byte[5 * 1_048_576];
        csv.AsSpan().Fill((byte)'a');
        var json = new byte[5 * 1_048_576];
        json.AsSpan().Fill((byte)' ');
        json[0] = (byte)'[';
        json[^1] = (byte)']';
        Assert.Null(UploadRules.Check("a.csv", csv, All)); // warm up
        Assert.Null(UploadRules.Check("a.json", json, All));

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(UploadRules.Check("a.csv", csv, All));
        Assert.Null(UploadRules.Check("a.json", json, All));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 64 * 1024, $"Allocated {allocated:N0} bytes to check two 5 MB files.");
    }

    [Fact]
    public void Check_rejects_empty()
    {
        Assert.Equal("upload.empty", UploadRules.Check("a.pdf", [], All)!.Code);
    }

    [Theory]
    [InlineData("a.exe")]
    [InlineData("a.docx")]
    [InlineData("report.pdf.exe")]
    [InlineData("noextension")]
    [InlineData("")]
    public void Check_rejects_extension_not_in_accept(string name)
    {
        Assert.Equal("upload.type_not_allowed", UploadRules.Check(name, Utf8("%PDF-1"), UploadRules.ParseAccept("PDF"))!.Code);
    }

    [Fact]
    public void Check_extension_is_case_insensitive_and_accept_limits_types()
    {
        Assert.Null(UploadRules.Check("A.PDF", Utf8("%PDF-1"), UploadRules.ParseAccept("pdf")));
        Assert.Equal("upload.type_not_allowed", UploadRules.Check("a.xml", Utf8("<a/>"), UploadRules.ParseAccept("PDF"))!.Code);
    }

    [Fact]
    public void Check_accepts_png_and_jpg_headers()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2];
        byte[] jpg = [0xFF, 0xD8, 0xFF, 0xE0, 1];
        Assert.Null(UploadRules.Check("a.png", png, All));
        Assert.Null(UploadRules.Check("a.jpg", jpg, All));
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.png", jpg, All)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.jpg", png, All)!.Code);
    }

    [Fact]
    public void Check_accepts_tiff_in_either_byte_order_as_tif_or_tiff()
    {
        var tiff = UploadRules.ParseAccept("TIFF");
        byte[] little = [0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0];
        byte[] big = [0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8];
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2];

        Assert.Null(UploadRules.Check("scan.tif", little, tiff));
        Assert.Null(UploadRules.Check("SCAN.TIFF", big, tiff));
        Assert.Equal("upload.content_mismatch", UploadRules.Check("scan.tif", png, tiff)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("scan.tif", [0x49, 0x49, 0x2B, 0x00, 8, 0, 0, 0], tiff)!.Code); // BigTIFF
        Assert.Equal("upload.type_not_allowed", UploadRules.Check("scan.tif", little, All)!.Code); // not accepted unless listed
        Assert.Equal(".tif", UploadRules.Match("a.tiff", tiff)!.Extension);
        Assert.Equal("image/tiff", UploadRules.Types["TIFF"].ContentType);
        Assert.Null(UploadRules.ValidateAccept("PDF, TIFF"));
    }

    [Fact]
    public void MaxBytes_clamps_to_ceiling()
    {
        var ceiling = UploadRules.DefaultCeilingBytes;
        Assert.Equal(26_214_400L, ceiling);
        Assert.Equal(ceiling, UploadRules.MaxBytes("100mb", ceiling));
        Assert.Equal(ceiling, UploadRules.MaxBytes("garbage", ceiling));
        Assert.Equal(1_048_576L, UploadRules.MaxBytes("1mb", ceiling));
        Assert.Equal(10_485_760L, UploadRules.MaxBytes("10mb", ceiling));
        Assert.Equal(ceiling, UploadRules.MaxBytes("25mb", ceiling));
        Assert.Equal(2_000_000L, UploadRules.MaxBytes("25mb", 2_000_000L));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("PDF,,XML", false)]
    [InlineData("DOCX", false)]
    [InlineData("PDF, PDF", false)]
    [InlineData("pdf, xml", true)]
    [InlineData("PDF, XML, CSV", true)]
    public void ValidateAccept_cases(string accept, bool valid)
    {
        Assert.Equal(valid, UploadRules.ValidateAccept(accept) is null);
    }

    [Theory]
    [InlineData("..\\..\\evil.pdf")]
    [InlineData("con.pdf")]
    [InlineData("a/b\\c\u0001\u007f.pdf")]
    [InlineData("a..b.pdf")]
    public void SafeFileName_is_plain(string raw)
    {
        var name = UploadRules.SafeFileName(raw, ".pdf");
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('\\', name);
        Assert.DoesNotContain("..", name, StringComparison.Ordinal);
        Assert.DoesNotContain(name, c => char.IsControl(c));
        Assert.EndsWith(".pdf", name);
    }

    [Fact]
    public void SafeFileName_is_at_most_200_characters()
    {
        var name = UploadRules.SafeFileName(new string('a', 300) + ".pdf", ".pdf");
        Assert.True(name.Length <= 200);
        Assert.EndsWith(".pdf", name);
    }

    [Fact]
    public void Check_accepts_a_readable_workbook_and_refuses_others_named_xlsx()
    {
        var xlsx = UploadRules.ParseAccept("XLSX");
        var workbook = Ingestion.ExcelWorkbookTests.Workbook("""<row r="1"><c r="A1" t="inlineStr"><is><t>a</t></is></c></row>""");
        Assert.Null(UploadRules.Check("Customers.XLSX", workbook, xlsx));
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.xlsx", Utf8("a,b\n1,2"), xlsx)!.Code);
        Assert.Equal("upload.workbook_protected", UploadRules.Check("a.xlsx", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0], xlsx)!.Code);
        Assert.Equal("upload.workbook_empty", UploadRules.Check("a.xlsx", Ingestion.ExcelWorkbookTests.Workbook(""), xlsx)!.Code);
        Assert.Equal("upload.type_not_allowed", UploadRules.Check("a.xlsx", workbook, All)!.Code);
    }
}
