using System.Text.RegularExpressions;

namespace Verso.Rendering.Layout;

/// <summary>
/// Shared images in a layout (ADR 0050): an image element may name a shared image by key (<c>props.shared</c>) instead of holding its own
/// picture. Before rendering, the caller fills in each key's picture with <see cref="Bind"/>: the one frozen on a published version, or the
/// current one for a draft. A key left unbound renders as a missing image and is reported as an error.
/// </summary>
public static partial class SharedImages
{
    public const int MaxKeyLength = 48;

    public const string KeyRule = "Use 1–48 lower-case letters, digits or '-', starting with a letter.";

    /// <summary>At most this many different shared images in one template.</summary>
    public const int MaxPerLayout = 20;

    [GeneratedRegex("^[a-z][a-z0-9-]{0,47}$")]
    private static partial Regex KeyPattern();

    public static bool IsValidKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    /// <summary>The shared image keys the layout uses, in order of first use.</summary>
    public static IReadOnlyList<string> Keys(TemplateLayout layout) =>
        [.. Images(layout).Select(i => i.Shared).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The layout with each shared image's picture filled in from <paramref name="dataUris"/> (key → <c>data:</c> URI).
    /// Keys missing from the map stay empty; the renderers report them as <c>image.shared_missing</c>.
    /// </summary>
    public static TemplateLayout Bind(TemplateLayout layout, IReadOnlyDictionary<string, string> dataUris)
    {
        if (!Images(layout).Any(i => i.Shared is not null))
        {
            return layout;
        }

        LayoutElement Fill(LayoutElement e) =>
            e is ImageElement { Shared: { } key } image && dataUris.TryGetValue(key, out var uri) ? image with { DataUri = uri } : e;

        return layout with
        {
            Header = layout.Header with { Elements = [.. layout.Header.Elements.Select(p => p with { Element = Fill(p.Element) })] },
            Body = layout.Body with { Blocks = [.. layout.Body.Blocks.Select(b => b with { Element = Fill(b.Element) })] },
            Footer = layout.Footer with { Elements = [.. layout.Footer.Elements.Select(p => p with { Element = Fill(p.Element) })] },
        };
    }

    /// <summary>The message for a shared image with no picture.</summary>
    public static string MissingMessage(string key) =>
        $"The shared image '{key}' doesn't exist. Add it in Configuration, Shared images, or choose another image.";

    private static IEnumerable<ImageElement> Images(TemplateLayout layout) =>
        layout.Header.Elements.Select(p => p.Element)
            .Concat(layout.Body.Blocks.Select(b => b.Element))
            .Concat(layout.Footer.Elements.Select(p => p.Element))
            .OfType<ImageElement>();
}
