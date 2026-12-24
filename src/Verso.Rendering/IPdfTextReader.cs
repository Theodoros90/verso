namespace Verso.Rendering;

/// <summary>
/// Reads the text layer of a PDF and the values of its form fields (Extract fields step, ADR 0027 and ADR 0066). The contract lives here (pure) so use cases can depend on it; the implementation (PdfPig,
/// in Verso.Rendering.PdfCombine) is wired only in the Worker. The PDF may come from outside Verso (an upload, an email attachment): it is only read.
/// </summary>
public interface IPdfTextReader
{
    /// <summary>The text of at most <paramref name="maxPages"/> pages. Never throws for a bad PDF: the result says why there is no text.</summary>
    PdfText Read(byte[] pdf, int maxPages);
}

/// <param name="Text">The pages' text, joined by a blank line; null when <paramref name="Problem"/> is set or when the pages hold no text but the form has fields.</param>
/// <param name="Pages">Pages read (at most the limit).</param>
/// <param name="Problem">Null, <see cref="PdfText.NoText"/> (no text layer and no filled-in form field, such as a scan) or <see cref="PdfText.Unreadable"/> (encrypted or not a PDF).</param>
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

    /// <summary>The text and the form values are document content: ToString shows only their sizes.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Text = [{Text?.Length ?? 0} characters redacted], Pages = {Pages}, Problem = {Problem}, FormFields = [{FormFields.Count} redacted]");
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
