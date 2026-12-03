using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Executions;

/// <summary>
/// The Human review step (ADR 0029): the run stops until a person holding the chosen role looks at the values under one field of the data (normally what an
/// Extract fields step merged, such as <c>extracted</c>), next to the run's document, CORRECTS them if needed and approves, or declines. Approved leaves by
/// <c>approved</c> with the corrected values merged back; Declined by <c>rejected</c> (unconnected: Rejected <c>review.declined</c>). The waiting step keeps
/// the values shown and, once decided, the original values, the corrected ones and the names of the fields changed; the audit records only the names.
/// </summary>
public static class HumanReview
{
    public const string Approved = Approval.Approved;
    public const string Rejected = Approval.Rejected;

    public const int MaxValues = 50;
    public const int MaxTextLength = 1000;
    public const int MaxInstructionsLength = 500;

    /// <summary>
    /// The values a person reviews: <paramref name="data"/>[<paramref name="field"/>] must be an object of at most <see cref="MaxValues"/> plain values
    /// (text, numbers, true / false or null). Anything else (missing, a list, nested objects) can't be reviewed: a problem in the author's words.
    /// </summary>
    public static (JsonObject? Values, string? Problem) Reviewable(JsonElement data, string field)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return (null, $"The data has no group of values under '{field}' to review. Put the step after the step that fills it, such as Extract fields with result name '{field}'.");
        }

        var values = new JsonObject();
        foreach (var property in value.EnumerateObject())
        {
            if (values.Count == MaxValues)
            {
                return (null, $"'{field}' holds more than {MaxValues} values; a review shows at most {MaxValues}.");
            }

            if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                return (null, $"'{field}.{property.Name}' is a list or a group; a review shows only plain values (text, numbers, yes / no).");
            }

            values[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }

        return values.Count == 0 ? (null, $"'{field}' is empty: there is nothing to review.") : (values, null);
    }

    /// <summary>
    /// The values after the reviewer's corrections. Only fields that were shown may be sent (a missing one keeps its value). A field whose shown value was a
    /// number takes a number or null; true / false takes true / false or null; text takes text (trimmed, at most <see cref="MaxTextLength"/> characters) or
    /// null; a field shown empty (null) takes text, a number or null. Problems name the field, never a value. <paramref name="changed"/> lists the fields
    /// whose value differs from what was shown.
    /// </summary>
    public static (JsonObject? Corrected, List<string> Changed, Dictionary<string, string[]>? Problems) Correct(JsonObject shown, JsonElement? submitted)
    {
        var corrected = (JsonObject)shown.DeepClone();
        var changed = new List<string>();
        if (submitted is not { } values || values.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return (corrected, changed, null);
        }

        var problems = new Dictionary<string, string[]>();
        if (values.ValueKind != JsonValueKind.Object)
        {
            problems["values"] = ["Send the values as an object of field names and values."];
            return (null, changed, problems);
        }

        foreach (var property in values.EnumerateObject())
        {
            var key = $"values.{property.Name}";
            if (!shown.TryGetPropertyValue(property.Name, out var before))
            {
                problems[key] = ["This field was not part of the review."];
                continue;
            }

            var (after, problem) = Accept(before, property.Value);
            if (problem is not null)
            {
                problems[key] = [problem];
                continue;
            }

            if (!JsonNode.DeepEquals(before, after))
            {
                changed.Add(property.Name);
            }

            corrected[property.Name] = after;
        }

        return problems.Count > 0 ? (null, changed, problems) : (corrected, changed, null);
    }

    private static (JsonNode? Value, string? Problem) Accept(JsonNode? before, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return (null, null);
        }

        var kind = before?.GetValueKind();
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when kind is null or JsonValueKind.Number:
                return (JsonNode.Parse(value.GetRawText()), null);
            case JsonValueKind.True or JsonValueKind.False when kind is JsonValueKind.True or JsonValueKind.False:
                return (JsonValue.Create(value.GetBoolean()), null);
            case JsonValueKind.String when kind is null or JsonValueKind.String:
                var text = value.GetString()!.Trim();
                return text.Length > MaxTextLength ? (null, $"At most {MaxTextLength} characters.") : (JsonValue.Create(text), null);
            default:
                return (null, kind switch
                {
                    JsonValueKind.Number => "A number, or empty.",
                    JsonValueKind.True or JsonValueKind.False => "Yes or no, or empty.",
                    _ => "Text, or empty.",
                });
        }
    }
}
