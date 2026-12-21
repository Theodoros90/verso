using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Verso.Rendering;
using Verso.Rendering.PdfCombine;

namespace Verso.UnitTests.PdfCombine;

public sealed class PdfProtectTests
{
    private const string Password = "S3cret-Value";

    private static byte[] Pdf(int pages = 1)
    {
        using var document = new PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            document.AddPage();
        }

        using var stream = new MemoryStream();
        document.Save(stream, closeStream: false);
        return stream.ToArray();
    }

    private static byte[] Protect(bool print = true, bool copy = true) =>
        new PdfSharpProtector().Protect(Pdf(2), new PdfProtection(Password, print, copy));

    private static PdfDocument Open(byte[] bytes, string? password) =>
        password is null
            ? PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import)
            : PdfReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import);

    [Fact]
    public void Protected_pdf_opens_with_the_password_and_keeps_its_pages()
    {
        using var doc = Open(Protect(), Password);
        Assert.Equal(2, doc.PageCount);
        Assert.Contains("/Encrypt", System.Text.Encoding.Latin1.GetString(Protect())); // IsEncrypted is false on a document opened in Import mode
    }

    [Fact]
    public void Non_ascii_password_round_trips()
    {
        const string unicode = "Ünïcødé-Pass1";
        var bytes = new PdfSharpProtector().Protect(Pdf(2), new PdfProtection(unicode, true, true));

        using var doc = Open(bytes, unicode);
        Assert.Equal(2, doc.PageCount);
        Assert.ThrowsAny<Exception>(() => Open(bytes, "Unicode-Pass1"));
    }

    [Fact]
    public void Protected_pdf_does_not_open_without_the_password()
    {
        Assert.ThrowsAny<Exception>(() => Open(Protect(), null));
        Assert.ThrowsAny<Exception>(() => Open(Protect(), "wrong"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Permissions_follow_the_options(bool print, bool copy)
    {
        using var doc = Open(Protect(print, copy), Password);
        Assert.Equal(print, doc.SecuritySettings.PermitPrint);
        Assert.Equal(copy, doc.SecuritySettings.PermitExtractContent);
    }

    [Fact]
    public void Uses_aes_256()
    {
        // The /Encrypt dictionary is written as plain text in the file; PDFsharp keeps the trailer internal.
        var text = System.Text.Encoding.Latin1.GetString(Protect());
        Assert.Matches(@"/Filter\s*/Standard", text);
        Assert.Matches(@"/V\s+5\b", text);
        Assert.Matches(@"/R\s+6\b", text);
    }

    [Fact]
    public void An_encrypted_pdf_is_refused() =>
        Assert.Throws<PdfProtectException>(() => new PdfSharpProtector().Protect(Protect(), new PdfProtection(Password, true, true)));

    [Fact]
    public void Not_a_pdf_is_refused() =>
        Assert.Throws<PdfProtectException>(() => new PdfSharpProtector().Protect("hello"u8.ToArray(), new PdfProtection(Password, true, true)));

    [Fact]
    public void Exception_message_never_holds_the_password()
    {
        var ex = Assert.Throws<PdfProtectException>(() => new PdfSharpProtector().Protect("hello"u8.ToArray(), new PdfProtection(Password, true, true)));
        Assert.DoesNotContain(Password, ex.Message);
    }

    [Fact]
    public void Options_to_string_never_holds_the_password()
    {
        var text = new PdfProtection(Password, true, false).ToString();
        Assert.DoesNotContain(Password, text);
        Assert.Contains("AllowPrint = True", text);
        Assert.Contains("AllowCopy = False", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void An_empty_password_is_refused(string? password)
    {
        var ex = Assert.Throws<ArgumentException>(() => new PdfSharpProtector().Protect(Pdf(), new PdfProtection(password!, true, true)));
        Assert.Equal("options", ex.ParamName);
    }
}
