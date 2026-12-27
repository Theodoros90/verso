using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Email;

namespace Verso.Rendering.Layout;

/// <summary>The layout of an email template (ADR 0079): a subject, a theme and one column of blocks. As strict as the page layout.</summary>
public static partial class LayoutParser
{
    public const int EmailSchemaVersion = 1;
    public const int MaxEmailBlocks = 100;
    public const int MaxEmailSubjectChars = 200;

    /// <summary>Widest picture: the 600 px column less its 32 px margins.</summary>
    public const int MaxEmailImageWidthPx = 536;

    private static readonly string[] EmailTypes = ["text", "field", "table", "grid", "divider", "image", "button"];

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$")]
    private static partial Regex LanguagePattern();

    /// <summary>Whether a stored layout is an email's (its own root property), without validating it.</summary>
    public static bool IsEmail(JsonElement root) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("emailSchemaVersion", out _);

    public static (EmailDesign? Design, IReadOnlyList<LayoutError> Errors) ParseEmail(JsonElement root)
    {
        var ctx = new Context();
        if (root.ValueKind != JsonValueKind.Object)
        {
            ctx.Error("", "The layout must be a JSON object.");
            return (null, ctx.Errors);
        }

        ctx.AllowOnly(root, "", "emailSchemaVersion", "subject", "previewText", "theme", "blocks");
        if (!root.TryGetProperty("emailSchemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var v) || v != EmailSchemaVersion)
        {
            ctx.Error("emailSchemaVersion", $"Must be {EmailSchemaVersion}.");
        }

        var subject = ctx.String(root, "", "subject", required: true, maxLength: MaxEmailSubjectChars);
        if (subject is not null && string.IsNullOrWhiteSpace(subject))
        {
            ctx.Error("subject", "Required.");
        }

        var previewText = ctx.String(root, "", "previewText", required: false, maxLength: MaxEmailSubjectChars, allowEmpty: true) ?? "";
        var theme = ParseTheme(root, ctx);

        // What a block's style leaves out: 11 pt in the theme's font, and no colour of its own (it follows the theme, also in dark mode).
        ctx.Email = true;
        ctx.BaseStyle = new TextStyle(11, false, false, TextAlign.Left, "", theme.Font);
        var body = ParseBlocks(root, "", EmailTypes, ctx);
        if (ctx.ElementCount > MaxEmailBlocks)
        {
            ctx.Error("blocks", $"Too many blocks ({ctx.ElementCount}); at most {MaxEmailBlocks}.");
        }

        var layout = new TemplateLayout(FixedRegion.Empty, body, FixedRegion.Empty);
        if (SharedImages.Keys(layout).Count > SharedImages.MaxPerLayout)
        {
            ctx.Error("", $"Too many different shared images; at most {SharedImages.MaxPerLayout}.");
        }

        return ctx.Errors.Count == 0 ? (new EmailDesign(subject!, previewText, theme, layout), ctx.Errors) : (null, ctx.Errors);
    }

    public static (EmailDesign? Design, IReadOnlyList<LayoutError> Errors) ParseEmail(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseEmail(document.RootElement);
        }
        catch (JsonException)
        {
            return (null, [new LayoutError("", "Not valid JSON.")]);
        }
    }

    /// <summary>The shared images a stored layout names, whichever kind of template it belongs to (none when it isn't valid).</summary>
    public static IReadOnlyList<string> SharedImageKeys(string json)
    {
        using var document = JsonDocument.Parse(json);
        var layout = IsEmail(document.RootElement) ? ParseEmail(document.RootElement).Design?.Layout : Parse(document.RootElement).Layout;
        return layout is null ? [] : SharedImages.Keys(layout);
    }

    private static EmailTheme ParseTheme(JsonElement root, Context ctx)
    {
        var fallback = new EmailTheme(EmailTheme.DefaultAccent, EmailTheme.DefaultBackground, FontFamily.Sans, "en", true);
        if (!root.TryGetProperty("theme", out var theme) || !ctx.RequireObject(theme, "theme"))
        {
            return fallback;
        }

        ctx.AllowOnly(theme, "theme", "accent", "background", "font", "language", "darkMode");
        var language = ctx.String(theme, "theme", "language", required: false, maxLength: 12);
        if (language is not null && !LanguagePattern().IsMatch(language))
        {
            ctx.Error("theme.language", "Use a language code such as en, el or el-CY.");
        }

        return new EmailTheme(
            ctx.Color(theme, "theme", "accent") ?? fallback.Accent,
            ctx.Color(theme, "theme", "background") ?? fallback.Background,
            ctx.Enum(theme, "theme", "font", FontFamily.Sans),
            language ?? fallback.Language,
            ctx.Bool(theme, "theme", "darkMode") ?? fallback.DarkMode);
    }

    private static ButtonElement? ParseButton(string id, JsonElement props, string path, Context ctx)
    {
        ctx.AllowOnly(props, path, "label", "link", "color", "align");
        var label = ctx.String(props, path, "label", required: true, maxLength: 80);
        var link = EmailLinkOf(props, path, required: true, ctx);
        var color = ctx.Color(props, path, "color");
        var align = ctx.Enum(props, path, "align", TextAlign.Left);
        return label is null || link is null ? null : new ButtonElement(id, label, link, color, align);
    }

    private static string? EmailLinkOf(JsonElement props, string path, bool required, Context ctx)
    {
        var link = ctx.String(props, path, "link", required, EmailLink.MaxChars);
        if (link is not null && EmailLink.Validate(link) is { } problem)
        {
            ctx.Error($"{path}.link", problem);
            return null;
        }

        return link;
    }
}
