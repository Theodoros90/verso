namespace Verso.Rendering;

/// <summary>
/// Reads the text layer of a PDF (Extract fields step, ADR 0027). The contract lives here (pure) so use cases can depend on it; the implementation (PdfPig,
/// in Verso.Rendering.PdfCombine) is wired only in the Worker. The PDF may come from outside Verso (an upload, an email attachment): it is only read.
/// </summary>
public interface IPdfTextReader
{
    /// <summary>The text of at most <paramref name="maxPages"/> pages. Never throws for a bad PDF: the result says why there is no text.</summary>
    PdfText Read(byte[] pdf, int maxPages);
}

/// <param name="Text">The pages' text, joined by a blank line; null when <paramref name="Problem"/> is set.</param>
/// <param name="Pages">Pages read (at most the limit).</param>
/// <param name="Problem">Null, <see cref="PdfText.NoText"/> (no text layer, such as a scan) or <see cref="PdfText.Unreadable"/> (encrypted or not a PDF).</param>
public sealed record PdfText(string? Text, int Pages, string? Problem)
{
    public const string NoText = "no_text";
    public const string Unreadable = "unreadable";

    /// <summary>The text is document content: ToString shows only its length.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Text = [{Text?.Length ?? 0} characters redacted], Pages = {Pages}, Problem = {Problem}");
        return true;
    }
}
