using System.Globalization;
using System.Text;

namespace Verso.Rendering.Barcodes;

/// <summary>An inline SVG of a barcode for the HTML preview and the PDF. Numbers only, plus a colour that was validated as <c>#RRGGBB</c>.</summary>
public static class BarcodeSvg
{
    /// <param name="label">Text for screen readers (already HTML-encoded by the caller).</param>
    public static string Render(BarcodeSymbol symbol, string color, string label)
    {
        var q = symbol.QuietModules;
        var width = symbol.Width + (2 * q);
        // A linear code is one row stretched to any height; a QR code keeps its square shape.
        var height = symbol.IsLinear ? 1 : symbol.Height + (2 * q);
        var yOffset = symbol.IsLinear ? 0 : -q;
        var sb = new StringBuilder();
        var preserve = symbol.IsLinear ? "none" : "xMidYMid meet";
        sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" class=\"v-bc-svg\" viewBox=\"{-q} {yOffset} {width} {height}\" preserveAspectRatio=\"{preserve}\" shape-rendering=\"crispEdges\" role=\"img\" aria-label=\"{label}\">");
        sb.Append(CultureInfo.InvariantCulture, $"<rect x=\"{-q}\" y=\"{yOffset}\" width=\"{width}\" height=\"{height}\" fill=\"#fff\"/>");
        sb.Append(CultureInfo.InvariantCulture, $"<path fill=\"{color}\" d=\"");
        for (var y = 0; y < symbol.Height; y++)
        {
            var row = symbol.Rows[y];
            for (var x = 0; x < row.Length; x++)
            {
                if (!row[x])
                {
                    continue;
                }

                var start = x;
                while (x + 1 < row.Length && row[x + 1])
                {
                    x++;
                }

                var run = x - start + 1;
                sb.Append(CultureInfo.InvariantCulture, $"M{start} {y}h{run}v1h{-run}z");
            }
        }

        sb.Append("\"/></svg>");
        return sb.ToString();
    }
}
