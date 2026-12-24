using System.Text;
using UglyToad.PdfPig.Content;

namespace Verso.Rendering.PdfCombine;

/// <summary>
/// A page's text written from its words' positions (ADR 0067), so that a table's columns line up for the model that reads it. Words are grouped into lines by
/// their baseline, lines run top to bottom and words left to right; a word goes to the column its left edge falls on (in the page's median character width
/// from the leftmost word). Words closer than 1.5 character widths are joined by one space, wider gaps are padded to the word's column (at least two spaces).
/// A gap between lines of more than 2.2 font sizes gives a blank line. A heuristic, not a layout engine: rotated or overlapping text is not treated specially.
/// </summary>
internal static class PdfLayoutText
{
    /// <summary>Lines are at most this many columns wide; a word beyond it is joined by one space.</summary>
    public const int MaxColumns = 300;

    private const double JoinGap = 1.5;
    private const double SameLine = 0.4;
    private const double ParagraphGap = 2.2; // table rows are often spaced about twice the font size: not a paragraph

    public static string Page(Page page) => Write([.. page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text))]);

    internal static string Write(IReadOnlyList<Word> words)
    {
        if (words.Count == 0)
        {
            return "";
        }

        var charWidth = Median(words.Where(w => w.BoundingBox.Width > 0).Select(w => w.BoundingBox.Width / w.Text.Length), fallback: 5);
        var fontSize = Median(words.SelectMany(w => w.Letters).Select(l => l.PointSize).Where(s => s > 0), fallback: 10);
        var left = words.Min(w => w.BoundingBox.Left);

        // Top to bottom (PDF y grows upwards), then left to right; a new line when the baseline moves by more than SameLine font sizes.
        var lines = new List<(double Baseline, List<Word> Words)>();
        foreach (var word in words.OrderByDescending(Baseline).ThenBy(w => w.BoundingBox.Left))
        {
            var baseline = Baseline(word);
            if (lines.Count == 0 || Math.Abs(lines[^1].Baseline - baseline) > SameLine * fontSize)
            {
                lines.Add((baseline, [word]));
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
                if (lines[i - 1].Baseline - lines[i].Baseline > ParagraphGap * fontSize)
                {
                    text.Append('\n');
                }
            }

            text.Append(Line(lines[i].Words, left, charWidth));
        }

        return text.ToString();
    }

    private static string Line(List<Word> words, double left, double charWidth)
    {
        var line = new StringBuilder();
        double? previousRight = null;
        foreach (var word in words.OrderBy(w => w.BoundingBox.Left))
        {
            var column = (int)Math.Round((word.BoundingBox.Left - left) / charWidth);
            if (previousRight is null)
            {
                line.Append(' ', Math.Clamp(column, 0, MaxColumns));
            }
            else if (word.BoundingBox.Left - previousRight.Value < JoinGap * charWidth || column >= MaxColumns)
            {
                line.Append(' ');
            }
            else
            {
                line.Append(' ', Math.Max(2, column - line.Length));
            }

            line.Append(word.Text);
            previousRight = word.BoundingBox.Right;
        }

        return line.ToString().TrimEnd();
    }

    private static double Baseline(Word word) => word.Letters.Count > 0 ? word.Letters[0].StartBaseLine.Y : word.BoundingBox.Bottom;

    private static double Median(IEnumerable<double> values, double fallback)
    {
        var sorted = values.Where(v => double.IsFinite(v)).Order().ToList();
        return sorted.Count == 0 || sorted[sorted.Count / 2] <= 0 ? fallback : sorted[sorted.Count / 2];
    }
}
