using UglyToad.PdfPig.Content;

namespace Verso.Rendering.PdfCombine;

/// <summary>
/// A PDF page's text written from its words' positions (ADR 0067) through the shared <see cref="LayoutText"/> writer: each PdfPig word becomes a
/// <see cref="LayoutWord"/> (PDF y grows upwards, so it is negated; the font size is the median point size of its letters).
/// </summary>
internal static class PdfLayoutText
{
    public static string Page(Page page) => LayoutText.Write([.. page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text)).Select(Placed)]);

    private static LayoutWord Placed(Word word)
    {
        var baseline = word.Letters.Count > 0 ? word.Letters[0].StartBaseLine.Y : word.BoundingBox.Bottom;
        var sizes = word.Letters.Select(l => l.PointSize).Where(s => s > 0).Order().ToList();
        return new LayoutWord(word.Text, word.BoundingBox.Left, word.BoundingBox.Right, -baseline, sizes.Count == 0 ? 0 : sizes[sizes.Count / 2]);
    }
}
