using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Ingestion;

/// <summary>
/// Reads the lists ERP systems answer with (ADR 0096): OData v4 (<c>{ value: [...] }</c>), OData v2 (<c>{ d: { results: [...] } }</c>), NetSuite
/// (<c>{ items: [{ id, links }] }</c>) and, for any other system, the list at a path the author typed. Pure: no network, no database.
/// </summary>
public static partial class ErpRecords
{
    public const int MaxKeyLength = 200;
    private const int MaxDepth = 60;

    /// <summary>The list of records, or null when the answer has none where the system keeps it.</summary>
    public static IReadOnlyList<JsonElement>? List(string system, JsonElement body, string listPath)
    {
        JsonElement list = default;
        switch (system)
        {
            case ErpInputSettings.Dynamics or ErpInputSettings.Sap:
                if (!DataPath.TryResolve(body, "value", out list) && !DataPath.TryResolve(body, "d.results", out list))
                {
                    DataPath.TryResolve(body, "d", out list); // OData v2 services of the first version answer { d: [...] }
                }

                break;
            case ErpInputSettings.NetSuite:
                DataPath.TryResolve(body, "items", out list);
                break;
            default:
                if (listPath.Length == 0)
                {
                    list = body;
                }
                else
                {
                    DataPath.TryResolve(body, listPath, out list);
                }

                break;
        }

        return list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : null;
    }

    /// <summary>Whether the system says it has more records than this answer holds.</summary>
    public static bool HasMore(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && (body.TryGetProperty("@odata.nextLink", out _) || DataPath.TryResolve(body, "d.__next", out _)
            || (body.TryGetProperty("hasMore", out var more) && more.ValueKind == JsonValueKind.True));

    /// <summary>The key values as stable text, or null when one is missing, empty, too long, or not a text or a number.</summary>
    public static IReadOnlyList<string>? Key(JsonElement record, IReadOnlyList<string> fields)
    {
        var values = new List<string>(fields.Count);
        foreach (var field in fields)
        {
            if (!DataPath.TryResolve(record, field, out var value) || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
                || Executions.ApiFetchStep.ScalarText(value) is not { } text || string.IsNullOrWhiteSpace(text) || text.Length > MaxKeyLength)
            {
                return null;
            }

            values.Add(text);
        }

        return values;
    }

    /// <summary>
    /// <c>{ record: { ... } }</c>: the record without the system's own bookkeeping (OData annotations, <c>__metadata</c>, links that were not expanded,
    /// NetSuite's <c>links</c>). OData v2 dates (<c>/Date(ms)/</c>) become ISO 8601 and its expanded lists plain lists; numbers keep their digits. For any
    /// other system the record is taken as it is. Null when it can't be run data (too large, too deep or unreadable text).
    /// </summary>
    public static JsonDocument? Payload(string system, JsonElement record)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = MaxDepth + 4 }))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("record");
                Write(writer, system, record, 0);
                writer.WriteEndObject();
            }

            var document = JsonDocument.Parse(buffer.WrittenMemory);
            if (document.RootElement.GetRawText().Length <= Executions.ExecutionService.MaxDataChars)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or ArgumentException)
        {
            return null; // text with a lone surrogate, or nested too deep
        }
    }

    private static void Write(Utf8JsonWriter writer, string system, JsonElement value, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidOperationException("Too deep.");
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object when system == ErpInputSettings.Sap && Expanded(value) is { } results:
                Write(writer, system, results, depth);
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    if (!IsBookkeeping(system, property))
                    {
                        writer.WritePropertyName(property.Name);
                        Write(writer, system, property.Value, depth + 1);
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Write(writer, system, item, depth + 1);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                writer.WriteStringValue(system == ErpInputSettings.Sap ? IsoDate(text) ?? text : text);
                break;
            default:
                value.WriteTo(writer); // numbers with their own digits, true / false, null
                break;
        }
    }

    /// <summary>An expanded list of OData v2: an object whose only field is <c>results</c> (next to <c>__count</c> / <c>__next</c>).</summary>
    private static JsonElement? Expanded(JsonElement value) =>
        value.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
        && value.EnumerateObject().All(p => p.Name == "results" || p.Name.StartsWith("__", StringComparison.Ordinal)) ? results : null;

    private static bool IsBookkeeping(string system, JsonProperty property) => system switch
    {
        ErpInputSettings.Dynamics or ErpInputSettings.Sap => property.Name == "__metadata" || property.Name.Contains("@odata.", StringComparison.Ordinal)
            || (property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("__deferred", out _)),
        ErpInputSettings.NetSuite => property.Name == "links" && property.Value.ValueKind == JsonValueKind.Array,
        _ => false,
    };

    /// <summary><c>/Date(1767052800000)/</c> as <c>2025-12-30T00:00:00</c>; with an offset it is a moment, written in UTC with a Z. Null for any other text.</summary>
    internal static string? IsoDate(string text)
    {
        if (ODataDate().Match(text) is not { Success: true } match || !long.TryParse(match.Groups["ms"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms))
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF", CultureInfo.InvariantCulture) + (match.Groups["offset"].Success ? "Z" : "");
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^/Date\((?<ms>-?[0-9]{1,15})(?<offset>[+-][0-9]{1,4})?\)/$", RegexOptions.CultureInvariant)]
    private static partial Regex ODataDate();
}
