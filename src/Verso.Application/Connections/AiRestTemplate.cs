using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Verso.Application.Connections;

/// <summary>
/// The request and answer of a custom REST AI endpoint (ADR 0087 addendum 1). An administrator writes the JSON the endpoint takes, with pieces such as
/// <c>{{prompt}}</c> in its values, and where the model's answer is in the reply. It only places values: pieces are filled in once, as JSON strings or values,
/// so text from a document can't change the request's structure or bring in another piece.
/// </summary>
public static partial class AiRestTemplate
{
    public const int MaxLength = 20_000;
    public const int MaxPathLength = 200;

    private const string Model = "model";
    private const string System = "system";
    private const string Prompt = "prompt";
    private const string Messages = "messages";
    private const string Schema = "schema";
    private const string MaxTokens = "maxTokens";
    private static readonly string[] Pieces = [Model, System, Prompt, Messages, Schema, MaxTokens];

    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Piece();

    [GeneratedRegex(@"^(?:[A-Za-z_][A-Za-z0-9_-]*|\[[0-9]{1,3}\])(?:\.[A-Za-z_][A-Za-z0-9_-]*|\[[0-9]{1,3}\])*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Path();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_-]*|\[[0-9]{1,3}\]", RegexOptions.CultureInvariant)]
    private static partial Regex PathPart();

    /// <summary>What is wrong with a template, or null.</summary>
    public static string? Problem(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Length is 0 or > MaxLength)
        {
            return $"Write the JSON the endpoint takes (at most {MaxLength} characters).";
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(template);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "The request must be one JSON object: { … }.";
            }

            if (Check(document.RootElement, used) is { } problem)
            {
                return problem;
            }
        }
        catch (JsonException ex)
        {
            return $"This is not valid JSON (line {(ex.LineNumber ?? 0) + 1}). Pieces such as {{{{prompt}}}} go inside quotes.";
        }

        return used.Contains(Messages) || (used.Contains(System) && used.Contains(Prompt))
            ? null
            : "Use {{messages}}, or both {{system}} and {{prompt}}: without them the model doesn't get Verso's instructions and the text.";
    }

    public static bool IsValidPath(string path) => path.Length <= MaxPathLength && Path().IsMatch(path);

    /// <summary>The body for one chat request. The template must have passed <see cref="Problem"/>.</summary>
    public static JsonObject Fill(string template, string model, string system, IReadOnlyList<(bool Assistant, string Text)> turns, JsonArray messages, JsonObject schema, int maxTokens)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var prompt = turns.Count == 1 ? turns[0].Text : string.Join("\n\n", turns.Select(t => (t.Assistant ? "Assistant: " : "User: ") + t.Text));
        JsonNode Value(string piece) => piece switch
        {
            Model => model,
            System => system,
            Prompt => prompt,
            Messages => messages.DeepClone(),
            Schema => schema.DeepClone(),
            _ => maxTokens,
        };
        string Text(string piece) => piece switch
        {
            Model => model,
            System => system,
            Prompt => prompt,
            Messages => messages.ToJsonString(),
            Schema => schema.ToJsonString(),
            _ => maxTokens.ToString(CultureInfo.InvariantCulture),
        };

        JsonNode? Copy(JsonNode? node) => node switch
        {
            JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Copy(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Copy)]),
            JsonValue v when v.TryGetValue<string>(out var text) => Piece().Match(text) is { Success: true } whole && whole.Length == text.Length
                ? Value(whole.Groups[1].Value)
                : Piece().Replace(text, m => Text(m.Groups[1].Value)),
            _ => node?.DeepClone(),
        };

        return (JsonObject)Copy(JsonNode.Parse(template))!;
    }

    /// <summary>The value at the path of the reply; an undefined element when there is none.</summary>
    public static JsonElement Read(JsonElement? body, string path)
    {
        var current = body ?? default;
        foreach (var part in PathPart().Matches(path).Select(m => m.Value))
        {
            if (part[0] == '[')
            {
                var index = int.Parse(part[1..^1], CultureInfo.InvariantCulture);
                if (current.ValueKind != JsonValueKind.Array || index >= current.GetArrayLength())
                {
                    return default;
                }

                current = current[index];
            }
            else if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
            {
                return default;
            }
        }

        return current;
    }

    private static string? Check(JsonElement element, HashSet<string> used)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        return $"The name \"{property.Name}\" is there twice in the same object.";
                    }

                    if (property.Name.Contains("{{", StringComparison.Ordinal))
                    {
                        return "Pieces can only be used in values, not in names.";
                    }

                    if (Check(property.Value, used) is { } inside)
                    {
                        return inside;
                    }
                }

                return null;
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(e => Check(e, used)).FirstOrDefault(p => p is not null);
            case JsonValueKind.String:
                foreach (var name in Piece().Matches(element.GetString()!).Select(m => m.Groups[1].Value))
                {
                    if (!Pieces.Contains(name))
                    {
                        return $"{{{{{name}}}}} is not known. Use: {string.Join(", ", Pieces.Select(p => $"{{{{{p}}}}}"))}.";
                    }

                    used.Add(name);
                }

                return null;
            default:
                return null;
        }
    }
}
