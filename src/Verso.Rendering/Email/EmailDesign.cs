using Verso.Rendering.Layout;

namespace Verso.Rendering.Email;

/// <summary>Look of an email template (ADR 0079). Colours are validated <c>#RRGGBB</c>.</summary>
/// <param name="Language">The message's language (<c>lang</c>), such as <c>en</c> or <c>el-CY</c>.</param>
public sealed record EmailTheme(string Accent, string Background, FontFamily Font, string Language, bool DarkMode)
{
    public const string DefaultAccent = "#1A3442";
    public const string DefaultBackground = "#F2F4F6";
}

/// <summary>
/// The parsed layout of an email template (ADR 0079). <paramref name="Layout"/> holds the blocks as its body (header and footer stay empty), so
/// shared images are found and filled in as in a page layout. A text colour left out in the JSON is the empty string: it follows the theme.
/// </summary>
/// <param name="Subject">One line; may contain <c>{{path}}</c> tokens.</param>
/// <param name="PreviewText">The short line mail apps show next to the subject; may contain tokens or be empty.</param>
public sealed record EmailDesign(string Subject, string PreviewText, EmailTheme Theme, TemplateLayout Layout);
