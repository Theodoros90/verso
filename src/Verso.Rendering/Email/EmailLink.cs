using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Rendering.Email;

/// <summary>
/// The link of a button or image in an email template (ADR 0079): either one field alone, whose value is the whole address, or a typed address with
/// fields after the server name, each written URL-encoded, so data can never send the reader to another site.
/// </summary>
public static partial class EmailLink
{
    public const int MaxChars = 500;

    private const string Rule = "Use a full http, https or mailto address, or one field such as {{payment.url}} alone.";

    /// <summary>A typed address up to the end of its server name: nothing before the first field may leave the server open.</summary>
    [GeneratedRegex(@"^(https?://[^/?#{}\s@\\]+[/?#]|mailto:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FixedStart();

    /// <summary>What is wrong with a link as typed, or null.</summary>
    public static string? Validate(string link)
    {
        var parts = TextTemplate.Parse(link);
        if (parts.OfType<MalformedTokenPart>().FirstOrDefault() is { } bad)
        {
            return $"'{bad.Source}' isn't a valid field. Use {{{{path}}}}.";
        }

        if (parts is [TokenPart])
        {
            return null;
        }

        if (!parts.Any(p => p is TokenPart))
        {
            return IsSafe(link) ? null : Rule;
        }

        // Every literal piece must be plain address text, and the first one must already name the server.
        if (parts.OfType<LiteralPart>().Any(p => p.Text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
        {
            return "A link can't contain spaces or line breaks.";
        }

        return parts[0] is LiteralPart first && FixedStart().IsMatch(first.Text)
            ? null
            : "Fields can't be part of the server name: type the address up to the first '/', such as https://pay.example.com/{{invoice.number}}, or use one field alone.";
    }

    /// <summary>The address for this data. <c>Url</c> is null when it can't be used: a field has no value (<c>Missing</c>) or the result isn't a safe address.</summary>
    public static (string? Url, IReadOnlyList<string> Missing) Resolve(string link, JsonElement data, FormatOptions? formats)
    {
        var parts = TextTemplate.Parse(link);
        var alone = parts is [TokenPart];
        var url = new StringBuilder();
        var missing = new List<string>();
        foreach (var part in parts)
        {
            if (part is TokenPart token)
            {
                var value = PatternText.Resolve(token.Source, data, formats);
                missing.AddRange(value.Missing);
                url.Append(alone ? value.Text.Trim() : Uri.EscapeDataString(value.Text));
            }
            else if (part is LiteralPart literal)
            {
                url.Append(literal.Text);
            }
        }

        var text = url.ToString();
        return (missing.Count == 0 && IsSafe(text) ? text : null, missing);
    }

    internal static bool IsSafe(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" or "mailto"
        && !url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
}
