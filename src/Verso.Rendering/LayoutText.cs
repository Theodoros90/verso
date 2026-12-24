using System.Text;

namespace Verso.Rendering;

/// <summary>
/// One word placed on a page, for <see cref="LayoutText"/>. Coordinates grow to the right and <b>downwards</b> (as in an image); a PDF reader turns its
/// upward y into this. <paramref name="FontSize"/> is the word's height in the same unit (a PDF's point size, an OCR word's box height).
/// </summary>
public readonly record struct LayoutWord(string Text, double Left, double Right, double Baseline, double FontSize)
{
    /// <summary>The word is document content: ToString shows only its length.</summary>
    public override string ToString() => $"LayoutWord [{Text?.Length ?? 0} characters redacted]";
}

/// <summary>
/// A page's text written from its words' positions (ADR 0067; shared by the PDF reader and OCR, ADR 0068), so that a table's columns line up for the model that
/// reads it. Words are grouped into lines by their baseline, lines run top to bottom and words left to right; a word goes to the column its left edge falls on
/// (in the page's median character width from the leftmost word). Words closer than 1.5 character widths are joined by one space, wider gaps are padded to the
/// word's column (at least two spaces). A gap between lines of more than 2.2 font sizes gives a blank line. A heuristic, not a layout engine: rotated or
/// overlapping text is not treated specially.
/// </summary>
public static class LayoutText
{
    /// <summary>Lines are at most this many columns wide; a word beyond it is joined by one space.</summary>
    public const int MaxColumns = 300;

    private const double JoinGap = 1.5;
    private const double SameLine = 0.4;
    private const double ParagraphGap = 2.2; // table rows are often spaced about twice the font size: not a paragraph

    public static string Write(IReadOnlyList<LayoutWord> placed)
    {
        ArgumentNullException.ThrowIfNull(placed);
        var words = placed.Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        if (words.Count == 0)
        {
            return "";
        }

        var charWidth = Median(words.Where(w => w.Right > w.Left).Select(w => (w.Right - w.Left) / w.Text.Length), fallback: 5);
        var fontSize = Median(words.Select(w => w.FontSize).Where(s => s > 0), fallback: 10);
        var left = words.Min(w => w.Left);

        // Top to bottom, then left to right; a new line when the baseline moves by more than SameLine font sizes.
        var lines = new List<(double Baseline, List<LayoutWord> Words)>();
        foreach (var word in words.OrderBy(w => w.Baseline).ThenBy(w => w.Left))
        {
            if (lines.Count == 0 || Math.Abs(word.Baseline - lines[^1].Baseline) > SameLine * fontSize)
            {
                lines.Add((word.Baseline, new List<LayoutWord> { word }));
            }
            else
            {
                lines[^1].Words.Add(word);
            }
        }

        var text = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                text.Append('\n');
                if (lines[i].Baseline - lines[i - 1].Baseline > ParagraphGap * fontSize)
                {
                    text.Append('\n');
                }
            }

            text.Append(Line(lines[i].Words, left, charWidth));
        }

        return text.ToString();
    }

    private static string Line(List<LayoutWord> words, double left, double charWidth)
    {
        var line = new StringBuilder();
        double? previousRight = null;
        foreach (var word in words.OrderBy(w => w.Left))
        {
            var column = (int)Math.Round((word.Left - left) / charWidth);
            if (previousRight is null)
            {
                line.Append(' ', Math.Clamp(column, 0, MaxColumns));
            }
            else if (word.Left - previousRight.Value < JoinGap * charWidth || column >= MaxColumns)
            {
                line.Append(' ');
            }
            else
            {
                line.Append(' ', Math.Max(2, column - line.Length));
            }

            line.Append(word.Text);
            previousRight = word.Right;
        }

        return line.ToString().TrimEnd();
    }

    private static double Median(IEnumerable<double> values, double fallback)
    {
        var sorted = values.Where(double.IsFinite).Order().ToList();
        return sorted.Count == 0 || sorted[sorted.Count / 2] <= 0 ? fallback : sorted[sorted.Count / 2];
    }
}
