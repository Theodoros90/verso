using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Workflows;

namespace Verso.Application.Executions;

/// <summary>Settings of the Generate HTML email step (ADR 0004) and what Send email reads back from its files (ADR 0079).</summary>
public static partial class GenerateEmailStep
{
    public const string SourceTyped = "typed";
    public const string SourceTemplate = "template";

    /// <summary>Whether the message comes from an email template; a step saved before ADR 0079 has no source and holds its own text.</summary>
    public static bool FromTemplate(JsonElement config) => Text(config, "source") == SourceTemplate;

    /// <summary>The settings a step needs: its own texts, or a template and its version.</summary>
    public static IEnumerable<(string Field, string Message)> Missing(JsonElement config)
    {
        (string Field, string Title)[] needed = FromTemplate(config)
            ? [("templateId", "Email template"), ("templateVersion", "Template version")]
            : [("layout", "Email layout"), ("subject", "Subject"), ("body", "Body")];
        foreach (var (field, title) in needed.Where(n => string.IsNullOrWhiteSpace(Text(config, n.Field))))
        {
            yield return (field, $"{title} is required.");
        }

        if (!FromTemplate(config) && !(config.ValueKind == JsonValueKind.Object && config.TryGetProperty("darkMode", out var dark) && dark.ValueKind != JsonValueKind.Null))
        {
            yield return ("darkMode", "Support dark mode is required.");
        }
    }

    [GeneratedRegex("<title>([^<]*)</title>", RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    /// <summary>The subject of an HTML email Verso made: its <c>&lt;title&gt;</c>, which both renderers write. Null when there is none.</summary>
    public static string? SubjectOf(string html) => Title().Match(html) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;

    [GeneratedRegex("(?<=<img [^<>]*src=\")data:(image/(?:png|jpeg));base64,([A-Za-z0-9+/=]+)(?=\")", RegexOptions.CultureInvariant)]
    private static partial Regex Picture();

    /// <summary>
    /// Moves the pictures of a stored HTML email into inline parts of the message (<c>cid:</c>), because mail programs such as Gmail and Outlook don't show
    /// <c>data:</c> pictures. The same picture used twice is sent once. An email without pictures comes back unchanged.
    /// </summary>
    public static (string Html, IReadOnlyList<EmailPicture> Pictures) InlinePictures(string html)
    {
        var pictures = new Dictionary<string, EmailPicture>(StringComparer.Ordinal);
        var rewritten = Picture().Replace(html, m =>
        {
            if (!pictures.TryGetValue(m.Value, out var picture))
            {
                var number = pictures.Count + 1;
                var extension = m.Groups[1].Value == "image/png" ? "png" : "jpg";
                picture = new EmailPicture($"picture{number}.verso", $"picture{number}.{extension}", m.Groups[1].Value, Convert.FromBase64String(m.Groups[2].Value));
                pictures.Add(m.Value, picture);
            }

            return "cid:" + picture.ContentId;
        });
        return (rewritten, [.. pictures.Values]);
    }

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
