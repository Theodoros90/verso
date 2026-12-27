using System.Text;
using Verso.Application.Printing;

namespace Verso.UnitTests.Printing;

/// <summary>The IPP bytes Verso writes and reads (RFC 8010), written out by hand so an error in the writer can't hide behind the reader.</summary>
public sealed class IppMessagesTests
{
    private static byte[] Bytes(params object[] parts) =>
        [.. parts.SelectMany(p => p switch { int i => [(byte)i], string s => Encoding.ASCII.GetBytes(s), byte[] b => b, _ => throw new ArgumentException("part") })];

    /// <summary>tag, name length, name, value length, value.</summary>
    private static byte[] Attr(int tag, string name, byte[] value) => Bytes(tag, 0, name.Length, name, value.Length >> 8, value.Length & 255, value);

    private static byte[] Attr(int tag, string name, string value) => Attr(tag, name, Encoding.ASCII.GetBytes(value));

    private static byte[] Answer(params object[] attributes) => Bytes([1, 1, 0, 0, Bytes(0, 0, 0, 1), .. attributes, 3]);

    [Fact]
    public void A_request_has_the_header_the_three_first_attributes_the_job_group_and_the_document()
    {
        var request = new IppRequestWriter(IppOperation.PrintJob, 1, "ipps://p.example.test:631/ipp/print");
        request.AddName("requesting-user-name", "verso");
        request.AddBoolean("ipp-attribute-fidelity", true);
        request.BeginJobAttributes();
        request.AddInteger("copies", 258);
        request.AddKeywords("sides", "one-sided");

        Assert.Equal(
            Bytes(
                1, 1, 0, 2, 0, 0, 0, 1, // version 1.1, Print-Job, request id 1
                1,
                Attr(0x47, "attributes-charset", "utf-8"),
                Attr(0x48, "attributes-natural-language", "en"),
                Attr(0x45, "printer-uri", "ipps://p.example.test:631/ipp/print"),
                Attr(0x42, "requesting-user-name", "verso"),
                Attr(0x22, "ipp-attribute-fidelity", Bytes(1)),
                2,
                Attr(0x21, "copies", Bytes(0, 0, 1, 2)),
                Attr(0x44, "sides", "one-sided"),
                3, "%PDF"),
            request.ToArray("%PDF"u8));
    }

    [Fact]
    public void Further_values_have_an_empty_name_and_a_tray_is_a_collection()
    {
        var request = new IppRequestWriter(IppOperation.GetPrinterAttributes, 1, "u");
        request.AddKeywords("requested-attributes", "a", "b");
        request.AddMediaCollection((21000, 29700), "tray-2");

        var expected = Bytes(
            Attr(0x44, "requested-attributes", "a"), Attr(0x44, "", "b"),
            Attr(0x34, "media-col", ""),
            Attr(0x4A, "", "media-size"), Attr(0x34, "", ""),
            Attr(0x4A, "", "x-dimension"), Attr(0x21, "", Bytes(0, 0, 0x52, 0x08)),
            Attr(0x4A, "", "y-dimension"), Attr(0x21, "", Bytes(0, 0, 0x74, 0x04)),
            Attr(0x37, "", ""),
            Attr(0x4A, "", "media-source"), Attr(0x44, "", "tray-2"),
            Attr(0x37, "", ""), 3);
        Assert.EndsWith(Convert.ToHexString(expected), Convert.ToHexString(request.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void An_answer_gives_its_values_and_skips_collections_and_unknown_kinds()
    {
        var answer = IppResponse.Parse(Bytes(
            2, 0, 0, 1, 0, 0, 0, 9, 1,
            Attr(0x47, "attributes-charset", "utf-8"),
            4,
            Attr(0x44, "sides-supported", "one-sided"), Attr(0x44, "", "two-sided-long-edge"),
            Attr(0x33, "copies-supported", Bytes(0, 0, 0, 1, 0, 0, 0, 99)),
            Attr(0x22, "printer-is-accepting-jobs", Bytes(0)),
            Attr(0x34, "media-col-default", ""), Attr(0x4A, "", "media-source"), Attr(0x44, "", "hidden"), Attr(0x37, "", ""),
            Attr(0x13, "printer-more-info", ""),
            Attr(0x23, "printer-state", Bytes(0, 0, 0, 3)),
            3, "ignored"));

        Assert.Equal((1, 9, true), (answer.Status, answer.RequestId, answer.IsSuccess));
        Assert.Equal(["one-sided", "two-sided-long-edge"], answer.Strings("sides-supported"));
        Assert.Equal(99, answer.Largest("copies-supported"));
        Assert.False(answer.Flag("printer-is-accepting-jobs"));
        Assert.Equal(3, answer.Number("printer-state"));
        Assert.Empty(answer.Strings("media-col-default"));
        Assert.Empty(answer.Strings("printer-more-info"));
        Assert.Null(answer.Number("absent"));
        Assert.Null(answer.Largest("absent"));
    }

    [Fact]
    public void A_second_group_cannot_change_an_attribute()
    {
        var answer = IppResponse.Parse(Answer(2, Attr(0x23, "job-state", Bytes(0, 0, 0, 3)), 2, Attr(0x23, "job-state", Bytes(0, 0, 0, 9))));

        Assert.Equal(3, answer.Number("job-state"));
    }

    public static TheoryData<string, byte[]> Damaged => new()
    {
        { "empty", [] },
        { "not IPP", Encoding.ASCII.GetBytes("<html>hello</html>") },
        { "header only", Bytes(1, 1, 0, 0, 0, 0, 0, 1) },
        { "no end tag", Bytes(1, 1, 0, 0, 0, 0, 0, 1, 1, Attr(0x44, "a", "b")) },
        { "a length past the end", Bytes(1, 1, 0, 0, 0, 0, 0, 1, 1, 0x44, 0, 1, "a", 0xFF, 0xFF, "b", 3) },
        { "a value without an attribute", Answer(1, Attr(0x44, "", "b")) },
        { "a short number", Answer(1, Attr(0x21, "a", Bytes(1, 2))) },
        { "a collection that never ends", Answer(1, Attr(0x34, "a", "")) },
        { "a collection that never began", Answer(1, Attr(0x44, "a", "b"), Attr(0x37, "", "")) },
        { "deep nesting", Answer([1, Attr(0x34, "a", ""), .. Enumerable.Repeat((object)Attr(0x34, "", ""), 20)]) },
        { "too many values", Answer([1, Attr(0x44, "a", "b"), .. Enumerable.Repeat((object)Attr(0x44, "", "b"), IppResponse.MaxValues)]) },
        { "too large", new byte[IppResponse.MaxBytes + 1] },
    };

    [Theory]
    [MemberData(nameof(Damaged))]
    public void A_damaged_answer_is_refused(string name, byte[] bytes)
    {
        Assert.NotEmpty(name);
        Assert.Throws<IppFormatException>(() => IppResponse.Parse(bytes));
    }

    [Theory]
    [InlineData("/ipp/print", true)]
    [InlineData("/", true)]
    [InlineData("/printers/HP%20LaserJet/.printer", true)] // a Windows print server
    [InlineData("ipp/print", false)]
    [InlineData("/ipp/../admin", false)]
    [InlineData("/ipp/%2e%2E/admin", false)]
    [InlineData("/a%2Fb", false)]
    [InlineData("/ipp?x=1", false)]
    [InlineData("/ipp#x", false)]
    [InlineData("/a b", false)]
    [InlineData("/a%2", false)]
    [InlineData("//evil.example.test\\x", false)]
    [InlineData("", false)]
    public void The_path_rule(string path, bool valid) => Assert.Equal(valid, PrinterRules.IsValidPath(path));

    [Fact]
    public void Settings_never_print_the_login()
    {
        var text = new PrinterSettings("p.example.test", 631, "/ipp/print", "", "user-x", "secret-x", TimeSpan.FromSeconds(1)).ToString();

        Assert.DoesNotContain("secret-x", text, StringComparison.Ordinal);
        Assert.DoesNotContain("user-x", text, StringComparison.Ordinal);
    }
}
