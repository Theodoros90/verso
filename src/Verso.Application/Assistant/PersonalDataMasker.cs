using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Verso.Application.Assistant;

/// <summary>
/// Masks personal data in run data before the Assistant stores or sends it (ADR 0045): every value under a key that names personal data becomes
/// <see cref="Mask"/>, and emails, IBANs and long digit runs (card, account and phone numbers) are masked wherever they occur. A filter by names and
/// patterns, not a guarantee: free text under an innocent key can still hold a name.
/// </summary>
public static partial class PersonalDataMasker
{
    public const string Mask = "«masked»";

    /// <summary>The masked copy of a JSON value.</summary>
    public static JsonNode? MaskNode(JsonNode? node, string? key = null)
    {
        if (key is not null && IsPersonalKey(key) && node is not (JsonObject or JsonArray))
        {
            return node is null ? null : JsonValue.Create(Mask);
        }

        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (k, v) in obj)
                {
                    copy[k] = IsPersonalKey(k) && v is not null ? (v is JsonObject or JsonArray ? MaskAll(v) : JsonValue.Create(Mask)) : MaskNode(v, k);
                }

                return copy;
            case JsonArray array:
                return new JsonArray([.. array.Select(item => MaskNode(item, key))]);
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(MaskText(text));
            case JsonValue value when value.TryGetValue<long>(out var number) && Math.Abs(number) >= 10_000_000:
                return JsonValue.Create(Mask); // 8+ digit integers: account, phone or card numbers rather than amounts
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Emails, IBANs and runs of 8 or more digits (spaces, dashes and a leading + allowed) in free text.</summary>
    public static string MaskText(string text)
    {
        var masked = EmailRegex().Replace(text, Mask);
        masked = IbanRegex().Replace(masked, Mask);
        return DigitsRegex().Replace(masked, Mask);
    }

    public static bool IsPersonalKey(string key) => PersonalKeyRegex().IsMatch(key);

    private static JsonNode MaskAll(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : MaskAll(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(i => i is null ? null : MaskAll(i))]),
        _ => JsonValue.Create(Mask),
    };

    [GeneratedRegex(
        @"name|e_?mail|phone|mobile|^tel|telephone|fax|address|street|city|post_?code|postal|zip|iban|bic|swift|account|acct|card|^pan$|tax|^vat|^tin$|ssn|social|national|passport|id_?number|identity|birth|^dob$|signature|contact|recipient|holder|ip_?addr",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PersonalKeyRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]){11,30}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IbanRegex();

    // 8+ digits, but not an ISO date (2026-12-14 has eight).
    [GeneratedRegex(@"(?<!\d)(?!\d{4}-\d{2}-\d{2}(?!\d))\+?\d(?:[ \-]?\d){7,}", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsRegex();
}

/// <summary>
/// How the Assistant writes JSON for the model: non-ASCII text (Greek, «masked») as it is rather than as \u escapes, so the model reads it. Never used for
/// HTML: the page shows answers as text.
/// </summary>
internal static class AssistantJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
