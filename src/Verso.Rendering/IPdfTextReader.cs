namespace Verso.Rendering;

/// <summary>
/// Reads the text layer of a PDF and the values of its form fields (Extract fields step, ADR 0027 and ADR 0066). The contract lives here (pure) so use cases can depend on it; the implementation (PdfPig,
/// in Verso.Rendering.PdfCombine) is wired only in the Worker. The PDF may come from outside Verso (an upload, an email attachment): it is only read.
/// </summary>
public interface IPdfTextReader
{
    /// <summary>The text of at most <paramref name="maxPages"/> pages. Never throws for a bad PDF: the result says why there is no text.</summary>
    PdfText Read(byte[] pdf, int maxPages);

    /// <summary>
    /// As <see cref="Read(byte[], int)"/>, and for at most <paramref name="maxImagePages"/> pages without text the page's scanned picture for OCR (ADR 0068):
    /// <see cref="PdfText.ImagePages"/>, and <see cref="PdfText.PageTexts"/> so the caller can put the recognised text back in page order. A reader that
    /// can't take pictures out of a PDF returns no image pages.
    /// </summary>
    PdfText Read(byte[] pdf, int maxPages, int maxImagePages) => Read(pdf, maxPages);

    /// <summary>
    /// As <see cref="Read(byte[], int, int)"/>, but also gives the picture of a page that has text (ADR 0090): many scanners add a text layer, which usually
    /// misses the handwriting. <see cref="PdfPageImage.HasVisibleText"/> tells such a scan from a digital page with a background picture.
    /// </summary>
    PdfText ReadWithPictures(byte[] pdf, int maxPages, int maxImagePages) => Read(pdf, maxPages, maxImagePages);
}

/// <summary>
/// The scanned picture of one PDF page without text (ADR 0068): its 1-based page number and the image as PNG or JPEG bytes, or why it can't be read through OCR
/// (<see cref="PdfPageImage.Unsupported"/>: JBIG2, JPEG 2000 or a picture PdfPig can't decode; <see cref="PdfPageImage.TooLarge"/>: over the
/// <see cref="ImageHeader"/> limits, refused before decoding).
/// </summary>
public sealed record PdfPageImage(int Page, byte[]? Image, string? Problem)
{
    public const string Unsupported = "ocr_page_unsupported";
    public const string TooLarge = "ocr_image_too_large";

    /// <summary>The page also shows text of its own, which is not part of the picture (ADR 0090). A scanner's text layer is invisible and doesn't count.</summary>
    public bool HasVisibleText { get; init; }

    /// <summary>The picture is document content: ToString shows only its size.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Page = {Page}, Image = [{Image?.Length ?? 0} bytes redacted], Problem = {Problem}");
        return true;
    }
}

/// <param name="Text">The pages' text, joined by a blank line; null when <paramref name="Problem"/> is set or when the pages hold no text but the form has fields.</param>
/// <param name="Pages">Pages read (at most the limit).</param>
/// <param name="Problem">Null, <see cref="PdfText.NoText"/> (no text layer, no filled-in form field and, when asked for, no scanned page picture) or <see cref="PdfText.Unreadable"/> (encrypted or not a PDF).</param>
public sealed record PdfText(string? Text, int Pages, string? Problem)
{
    public const string NoText = "no_text";
    public const string Unreadable = "unreadable";

    /// <summary>At most this many form fields are read (ADR 0066); the rest are left out.</summary>
    public const int MaxFormFields = 200;

    /// <summary>A form field's name and its value are each cut to this many characters (ADR 0066).</summary>
    public const int MaxFormNameLength = 100;

    public const int MaxFormValueLength = 1000;

    /// <summary>
    /// The values of a fillable PDF's form fields (AcroForm, ADR 0066), in the form's order: text, check box (Yes / No), radio group (the chosen option),
    /// combo and list box (the chosen options). Signature fields and buttons are never read. Empty when the PDF has no form.
    /// </summary>
    public IReadOnlyList<PdfFormField> FormFields { get; init; } = [];

    /// <summary>Each read page's text in page order ("" for a page without text); empty when the reader was not asked for image pages (ADR 0068).</summary>
    public IReadOnlyList<string> PageTexts { get; init; } = [];

    /// <summary>The pages without text whose largest picture covers at least half the page, in page order (ADR 0068). Empty unless asked for.</summary>
    public IReadOnlyList<PdfPageImage> ImagePages { get; init; } = [];

    /// <summary>Pages without text that have such a picture but were beyond the image page limit, so were not taken out (ADR 0068).</summary>
    public int ImagePagesLeftOut { get; init; }

    /// <summary>The text and the form values are document content: ToString shows only their sizes.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Text = [{Text?.Length ?? 0} characters redacted], Pages = {Pages}, Problem = {Problem}, FormFields = [{FormFields.Count} redacted], ImagePages = {ImagePages.Count}");
        return true;
    }
}

/// <summary>One filled-in form field of a PDF (ADR 0066): its fully qualified name (parents' names joined by dots) and its value as text.</summary>
public sealed record PdfFormField(string Name, string Value)
{
    /// <summary>The name and the value come from the document: ToString shows only their lengths.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Name = [{Name.Length} characters redacted], Value = [{Value.Length} characters redacted]");
        return true;
    }
}
