using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;

namespace Verso.Rendering.Email;

/// <param name="Subject">One line, resolved. Also the document's <c>&lt;title&gt;</c>, where Send email reads it back.</param>
/// <param name="Html">A complete, self-contained document: table layout, inline styles, pictures as <c>data:</c> URIs, no scripts, no remote resources.</param>
public sealed record EmailTemplateResult(string Subject, string Html, IReadOnlyList<RenderIssue> Issues);

/// <summary>
/// Renders an email template (ADR 0079) with the run's data. Pure, like <see cref="HtmlRenderer"/>, whose bindings, issue codes and encoding it shares.
/// The markup is what mail programs understand: nested tables, inline styles, widths in pixels.
/// </summary>
public static partial class EmailTemplateRenderer
{
    public const int MaxTableRows = 200;

    /// <summary>All different pictures of one email together.</summary>
    public const int MaxImageBytes = 1024 * 1024;

    /// <summary>Gmail cuts a message whose HTML is longer than about this.</summary>
    public const int LargeHtmlBytes = 100 * 1024;

    private const string Text = "#2B3742";
    private const string Muted = "#6B7782";
    private const string Rule = "#DDE2E7";

    /// <summary>
    /// A picture's <c>src</c> as this renderer writes it. Not <c>NonBacktracking</c>: that engine needs gigabytes for a picture of a few hundred KB. The
    /// characters exclude the closing quote, so there is nothing to backtrack into.
    /// </summary>
    [GeneratedRegex("src=\"data:image/(?:png|jpeg);base64,[A-Za-z0-9+/=]+\"", RegexOptions.CultureInvariant)]
    private static partial Regex PictureSource();

    public static EmailTemplateResult Render(EmailDesign design, JsonElement data, RenderMode mode, FormatOptions? formats = null)
    {
        ArgumentNullException.ThrowIfNull(design);
        var ctx = new RenderContext(mode, formats);
        var theme = design.Theme;

        // The subject is a mail header: never more than one line, whatever the data holds.
        var subject = Line(design.Subject, "subject", data, ctx);
        var preview = Line(design.PreviewText, "previewText", data, ctx);
        if (subject.Length == 0)
        {
            ctx.Report(IssueSeverity.Error, "email.subject_empty", "The subject is empty.", "subject", null);
        }

        var rows = new StringBuilder();
        foreach (var block in design.Layout.Body.Blocks)
        {
            if (!ShowConditions.Shows(block.ShowWhen, block.Element.Id, data, ctx))
            {
                continue;
            }

            var top = Px(block.SpaceBeforeMm * 96 / 25.4m);
            rows.Append("<tr><td data-id=\"").Append(HtmlRenderer.Encode(block.Element.Id)).Append("\" style=\"padding:").Append(top).Append(" 0 0;\">")
                .Append(Block(block.Element, theme, data, ctx)).Append("</td></tr>\n");
        }

        var pictures = design.Layout.Body.Blocks.Select(b => b.Element).OfType<ImageElement>().Select(i => i.DataUri).Distinct(StringComparer.Ordinal)
            .Sum(uri => (long)(uri.Length - uri.IndexOf(',') - 1) * 3 / 4);
        if (pictures > MaxImageBytes)
        {
            ctx.Report(IssueSeverity.Error, "email.images_too_large", "The pictures of this email are larger than 1 MB together. Use smaller pictures.", "", null);
        }

        var font = Font(theme.Font);
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"").Append(theme.Language).Append("\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        if (theme.DarkMode)
        {
            html.Append("<meta name=\"color-scheme\" content=\"light dark\">\n<meta name=\"supported-color-schemes\" content=\"light dark\">\n");
        }

        html.Append("<title>").Append(HtmlRenderer.Encode(subject)).Append("</title>\n<style>\n")
            .Append("body{margin:0;padding:0;}\n@media only screen and (max-width:620px){.v-card{width:100%!important;}.v-pad{padding:20px!important;}}\n");
        if (mode == RenderMode.Preview)
        {
            html.Append(".v-missing{background:#FDECEC;color:#B42318;border:1px dashed #E5A9A3;}\n");
        }

        if (theme.DarkMode)
        {
            html.Append("@media (prefers-color-scheme:dark){.v-bg{background-color:#111418!important;}.v-card{background-color:#1B2026!important;}.v-text{color:#E6EAEE!important;}.v-muted{color:#9AA4AE!important;}.v-rule{border-color:#2D353D!important;}}\n");
        }

        html.Append("</style>\n</head>\n<body class=\"v-bg\" style=\"margin:0;padding:0;background-color:").Append(theme.Background).Append(";\">\n");
        if (preview.Length > 0)
        {
            html.Append("<div style=\"display:none;max-height:0;overflow:hidden;opacity:0;color:transparent;\">").Append(HtmlRenderer.Encode(preview)).Append("</div>\n");
        }

        html.Append("<table role=\"presentation\" class=\"v-bg\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"background-color:").Append(theme.Background)
            .Append(";\"><tr><td align=\"center\" style=\"padding:24px 12px;\">\n")
            .Append("<table role=\"presentation\" class=\"v-card\" width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"width:600px;max-width:100%;background-color:#FFFFFF;border-top:4px solid ")
            .Append(theme.Accent).Append(";\">\n<tr><td class=\"v-pad\" align=\"left\" style=\"padding:32px;font-family:").Append(font).Append(";\">\n")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\">\n").Append(rows)
            .Append("</table>\n</td></tr>\n</table>\n</td></tr></table>\n</body>\n</html>\n");

        var result = html.ToString();
        if (Encoding.UTF8.GetByteCount(PictureSource().Replace(result, "")) > LargeHtmlBytes)
        {
            ctx.Report(IssueSeverity.Warning, "email.html_large", "This email is longer than about 100 KB without its pictures. Gmail cuts messages of this size; put long lists in an attached document.", "", null);
        }

        return new EmailTemplateResult(subject, result, ctx.Issues);
    }

    private static string Line(string pattern, string field, JsonElement data, RenderContext ctx)
    {
        var resolved = PatternText.Resolve(pattern, data, ctx.Formats);
        foreach (var path in resolved.Missing)
        {
            ctx.Report(IssueSeverity.Error, "binding.missing", $"No value for '{path}' in the {(field == "subject" ? "subject" : "preview text")}.", field, path);
        }

        return string.Join(' ', resolved.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    private static string Block(LayoutElement element, EmailTheme theme, JsonElement data, RenderContext ctx) => element switch
    {
        TextElement t => $"<div{Styled(t.Style, null)}>{Lines(HtmlRenderer.RenderText(t.Text, t.Id, data, ctx, PageNumberMode.None))}</div>",
        FieldElement f => Field(f, data, ctx),
        TableElement t => Table(t, data, ctx),
        GridElement g => Grid(g, data, ctx),
        DividerElement d => d.Color.Length == 0
            ? $"<div class=\"v-rule\" style=\"border-top:{Px(Math.Max(1, d.ThicknessPt * 96 / 72))} solid {Rule};font-size:0;line-height:0;\">&nbsp;</div>"
            : $"<div style=\"border-top:{Px(Math.Max(1, d.ThicknessPt * 96 / 72))} solid {d.Color};font-size:0;line-height:0;\">&nbsp;</div>",
        ImageElement i => Image(i, data, ctx),
        ButtonElement b => Button(b, theme, data, ctx),
        _ => throw new ArgumentOutOfRangeException(nameof(element), element.GetType().Name, "This element can't be used in an email."),
    };

    private static string Field(FieldElement f, JsonElement data, RenderContext ctx)
    {
        var label = string.IsNullOrEmpty(f.Label) ? "" : $"<span class=\"v-muted\" style=\"color:{Muted};\">{HtmlRenderer.Encode(f.Label)}</span> ";
        return $"<div{Styled(f.Style, null)}>{label}{Lines(HtmlRenderer.ValueHtml(data, f.Binding, f.Filter, f.Id, f.Binding, ctx))}</div>";
    }

    private static string Table(TableElement t, JsonElement data, RenderContext ctx)
    {
        var html = new StringBuilder("<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"border-collapse:collapse;\"><tr>");
        foreach (var c in t.Columns)
        {
            html.Append("<th class=\"v-muted v-rule\"").Append(Width(c.WidthPct)).Append(" align=\"").Append(Align(c.Align)).Append("\" style=\"padding:6px 8px;border-bottom:2px solid ").Append(Rule)
                .Append(";font-family:").Append(Font(t.Style.Font)).Append(";font-size:12px;line-height:1.4;font-weight:600;text-align:").Append(Align(c.Align)).Append(";color:").Append(Muted).Append(";\">")
                .Append(HtmlRenderer.Encode(c.Header)).Append("</th>");
        }

        html.Append("</tr>");
        string Whole(string content) => $"<tr><td colspan=\"{t.Columns.Count.ToString(CultureInfo.InvariantCulture)}\"{Styled(t.Style, "padding:8px;")}>{content}</td></tr>";
        if (!DataPath.TryResolve(data, t.Binding, out var rows))
        {
            ctx.Report(IssueSeverity.Error, "binding.missing", $"No value for '{t.Binding}'.", t.Id, t.Binding);
        }
        else if (rows.ValueKind != JsonValueKind.Array)
        {
            ctx.Report(IssueSeverity.Error, "table.not_array", $"'{t.Binding}' must be a list for a repeating table.", t.Id, t.Binding);
        }
        else if (rows.GetArrayLength() > MaxTableRows)
        {
            ctx.Report(IssueSeverity.Error, "email.too_many_rows", $"'{t.Binding}' has {rows.GetArrayLength()} items; an email shows at most {MaxTableRows}. Put the list in an attached document.", t.Id, t.Binding);
        }
        else if (rows.GetArrayLength() == 0)
        {
            html.Append(string.IsNullOrEmpty(t.EmptyText) ? "" : Whole(HtmlRenderer.Encode(t.EmptyText)));
        }
        else
        {
            var index = 0;
            foreach (var row in rows.EnumerateArray())
            {
                html.Append("<tr>");
                foreach (var c in t.Columns)
                {
                    html.Append("<td align=\"").Append(Align(c.Align)).Append("\" class=\"v-rule\" style=\"padding:8px;border-bottom:1px solid ").Append(Rule).Append(";vertical-align:top;\"><div")
                        .Append(Styled(t.Style with { Align = c.Align }, null)).Append('>')
                        .Append(Lines(HtmlRenderer.ValueHtml(row, c.Binding, c.Filter, t.Id, $"{t.Binding}[{index}].{c.Binding}", ctx))).Append("</div></td>");
                }

                html.Append("</tr>");
                index++;
            }
        }

        return html.Append("</table>").ToString();
    }

    private static string Grid(GridElement g, JsonElement data, RenderContext ctx)
    {
        var html = new StringBuilder("<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"border-collapse:collapse;\">");
        var line = g.Borders switch
        {
            GridBorders.All => $"border:1px solid {g.BorderColor};",
            GridBorders.Rows => $"border-bottom:1px solid {g.BorderColor};",
            _ => "",
        };
        foreach (var row in g.Rows)
        {
            html.Append("<tr>");
            var column = 0;
            foreach (var cell in row.Cells)
            {
                // Widths sit on the cells: mail programs don't all read <col>.
                var widths = g.ColumnWidthsPct.Skip(column).Take(cell.Span).ToList();
                column += cell.Span;
                html.Append("<td").Append(cell.Span > 1 ? $" colspan=\"{cell.Span.ToString(CultureInfo.InvariantCulture)}\"" : "")
                    .Append(Width(widths.Count > 0 && widths.All(w => w is not null) ? widths.Sum() : null))
                    .Append(" align=\"").Append(Align(cell.Style.Align)).Append('"')
                    .Append(cell.Fill is null ? "" : $" bgcolor=\"{cell.Fill}\"")
                    // A filled cell keeps its fill in dark mode, so its text must keep its dark colour too.
                    .Append(Styled(cell.Style, $"padding:6px 8px;vertical-align:top;{line}{(cell.Fill is null ? "" : $"background-color:{cell.Fill};")}", followsTheme: cell.Fill is null))
                    .Append('>').Append(Lines(HtmlRenderer.RenderText(cell.Text, g.Id, data, ctx, PageNumberMode.None))).Append("</td>");
            }

            html.Append("</tr>");
        }

        return html.Append("</table>").ToString();
    }

    private static string Image(ImageElement i, JsonElement data, RenderContext ctx)
    {
        var width = i.WidthPx.ToString(CultureInfo.InvariantCulture);
        string picture;
        if (i.DataUri.Length == 0)
        {
            ctx.Report(IssueSeverity.Error, "image.shared_missing", SharedImages.MissingMessage(i.Shared ?? ""), i.Id, null);
            picture = $"<div style=\"border:1px dashed #C4CDD6;width:{width}px;max-width:100%;height:40px;\"></div>";
        }
        else
        {
            picture = $"<img width=\"{width}\" alt=\"{HtmlRenderer.Encode(i.Alt)}\" border=\"0\" style=\"display:inline-block;width:{width}px;max-width:100%;height:auto;border:0;\" src=\"{i.DataUri}\">";
        }

        if (i.Link is not null && Link(i.Link, i.Id, data, ctx) is { } url)
        {
            picture = $"<a href=\"{HtmlRenderer.Encode(url)}\">{picture}</a>";
        }

        return $"<div align=\"{Align(i.Align)}\" style=\"text-align:{Align(i.Align)};font-size:14px;color:{Muted};\">{picture}</div>";
    }

    private static string Button(ButtonElement b, EmailTheme theme, JsonElement data, RenderContext ctx)
    {
        var fill = b.Color ?? theme.Accent;
        var url = Link(b.Link, b.Id, data, ctx);
        var label = HtmlRenderer.RenderText(b.Label, b.Id, data, ctx, PageNumberMode.None);
        var style = $"display:inline-block;padding:12px 22px;font-family:{Font(theme.Font)};font-size:15px;line-height:1.3;font-weight:600;color:{TextOn(fill)};text-decoration:none;";
        var inner = url is null ? $"<span style=\"{style}\">{label}</span>" : $"<a href=\"{HtmlRenderer.Encode(url)}\" style=\"{style}\">{label}</a>";
        return $"<table role=\"presentation\" align=\"{Align(b.Align)}\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr><td bgcolor=\"{fill}\" style=\"background-color:{fill};border-radius:4px;\">{inner}</td></tr></table>";
    }

    private static string? Link(string link, string elementId, JsonElement data, RenderContext ctx)
    {
        var (url, missing) = EmailLink.Resolve(link, data, ctx.Formats);
        foreach (var path in missing)
        {
            ctx.Report(IssueSeverity.Error, "binding.missing", $"No value for '{path}' in the link.", elementId, path);
        }

        if (url is null && missing.Count == 0)
        {
            ctx.Report(IssueSeverity.Error, "email.url_invalid", "The link must be a full http, https or mailto address.", elementId, null);
        }

        return url;
    }

    /// <summary>Class and inline style of a text; one without its own colour follows the theme, also in dark mode.</summary>
    private static string Styled(TextStyle s, string? extra, bool followsTheme = true)
    {
        var css = new StringBuilder(extra);
        css.Append("font-family:").Append(Font(s.Font)).Append(";font-size:").Append(Px(s.FontSizePt * 96 / 72)).Append(";line-height:1.5;color:").Append(s.Color.Length == 0 ? Text : s.Color).Append(';');
        if (s.Bold)
        {
            css.Append("font-weight:600;");
        }

        if (s.Italic)
        {
            css.Append("font-style:italic;");
        }

        if (s.Align != TextAlign.Left)
        {
            css.Append("text-align:").Append(Align(s.Align)).Append(';');
        }

        return $"{(followsTheme && s.Color.Length == 0 ? " class=\"v-text\"" : "")} style=\"{css}\"";
    }

    /// <summary>The encoder writes a line break as a character reference; mail programs need a tag.</summary>
    private static string Lines(string encoded) => encoded.Replace("&#xD;", "", StringComparison.Ordinal).Replace("&#xA;", "<br>", StringComparison.Ordinal);

    /// <summary>White or dark text, whichever is readable on the colour.</summary>
    private static string TextOn(string color)
    {
        var rgb = int.Parse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var brightness = (((rgb >> 16) & 255) * 299 + ((rgb >> 8) & 255) * 587 + (rgb & 255) * 114) / 1000;
        return brightness > 150 ? "#1A2630" : "#FFFFFF";
    }

    private static string Font(FontFamily font) => font switch
    {
        FontFamily.Serif => "Georgia,'Times New Roman',serif",
        FontFamily.Mono => "Consolas,'Courier New',monospace",
        _ => "'Segoe UI',Helvetica,Arial,sans-serif",
    };

    private static string Align(TextAlign align) => align switch { TextAlign.Right => "right", TextAlign.Center => "center", _ => "left" };

    private static string Width(decimal? pct) => pct is { } w ? $" width=\"{w.ToString("0.##", CultureInfo.InvariantCulture)}%\"" : "";

    private static string Px(decimal value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture) + "px";
}
