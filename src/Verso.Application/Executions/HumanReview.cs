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

    /// <summary>A list of rows (ADR 0067) is shown as a table of at most this many rows, each of at most <see cref="MaxColumns"/> plain values.</summary>
    public const int MaxRows = 200;

    public const int MaxColumns = 20;

    /// <summary>
    /// The values a person reviews: <paramref name="data"/>[<paramref name="field"/>] must be an object of at most <see cref="MaxValues"/> plain values
    /// (text, numbers, true / false or null) or lists of rows (ADR 0067: at most <see cref="MaxRows"/> objects of at most <see cref="MaxColumns"/> plain
    /// values each; a list counts as one value). Anything else (missing, nested objects, other lists) can't be reviewed: a problem in the author's words.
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

            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                if (property.Value.GetArrayLength() > MaxRows)
                {
                    return (null, $"'{field}.{property.Name}' has more than {MaxRows} rows; a review shows at most {MaxRows}.");
                }

                foreach (var row in property.Value.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Any(c => c.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
                    {
                        return (null, $"'{field}.{property.Name}' is a list or a group that isn't rows of plain values; a review shows plain values (text, numbers, yes / no) and lists of rows of them.");
                    }

                    if (row.EnumerateObject().Count() > MaxColumns)
                    {
                        return (null, $"A row of '{field}.{property.Name}' has more than {MaxColumns} values; a review shows at most {MaxColumns} per row.");
                    }
                }
            }
            else if (property.Value.ValueKind == JsonValueKind.Object)
            {
                return (null, $"'{field}.{property.Name}' is a list or a group; a review shows only plain values (text, numbers, yes / no) and lists of rows of them.");
            }

            values[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }

        return values.Count == 0 ? (null, $"'{field}' is empty: there is nothing to review.") : (values, null);
    }

    /// <summary>
    /// The values after the reviewer's corrections. Only fields that were shown may be sent (a missing one keeps its value). A field whose shown value was a
    /// number takes a number or null; true / false takes true / false or null; text takes text (trimmed, at most <paramref name="maxTextLength"/> characters) or
    /// null; a field shown empty (null) takes text, a number or null. Problems name the field, never a value. <paramref name="changed"/> lists the fields
    /// whose value differs from what was shown.
    /// </summary>
    public static (JsonObject? Corrected, List<string> Changed, Dictionary<string, string[]>? Problems) Correct(JsonObject shown, JsonElement? submitted, int maxTextLength = MaxTextLength)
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

            if (before is JsonArray rows)
            {
                if (CorrectRows(property.Name, rows, property.Value, changed, problems, maxTextLength) is { } correctedRows)
                {
                    corrected[property.Name] = correctedRows;
                }

                continue;
            }

            var (after, problem) = Accept(before, property.Value, maxTextLength);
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

    /// <summary>
    /// A corrected list of rows (ADR 0067): the same number of rows as shown, each an object whose cells were shown, each cell checked like a single value
    /// (a cell not sent keeps its value). Changed cells are added to <paramref name="changed"/> as <c>list[row].column</c>; problems are keyed
    /// <c>values.list</c>, <c>values.list[row]</c> or <c>values.list[row].column</c> and never quote a value. Null when there is a problem.
    /// </summary>
    private static JsonArray? CorrectRows(string name, JsonArray shown, JsonElement submitted, List<string> changed, Dictionary<string, string[]> problems, int maxTextLength)
    {
        if (submitted.ValueKind != JsonValueKind.Array || submitted.GetArrayLength() != shown.Count)
        {
            problems[$"values.{name}"] = [$"Send the same {shown.Count} rows that were shown."];
            return null;
        }

        var corrected = (JsonArray)shown.DeepClone();
        var cellsChanged = new List<string>();
        var failed = false;
        var index = 0;
        foreach (var row in submitted.EnumerateArray())
        {
            var rowKey = $"{name}[{index}]";
            var before = shown[index] as JsonObject;
            if (row.ValueKind != JsonValueKind.Object || before is null)
            {
                problems[$"values.{rowKey}"] = ["Send a row as an object of column names and values."];
                failed = true;
                index++;
                continue;
            }

            foreach (var cell in row.EnumerateObject())
            {
                var cellKey = $"{rowKey}.{cell.Name}";
                if (!before.TryGetPropertyValue(cell.Name, out var shownCell))
                {
                    problems[$"values.{cellKey}"] = ["This column was not part of the review."];
                    failed = true;
                    continue;
                }

                var (after, problem) = Accept(shownCell, cell.Value, maxTextLength);
                if (problem is not null)
                {
                    problems[$"values.{cellKey}"] = [problem];
                    failed = true;
                    continue;
                }

                if (!JsonNode.DeepEquals(shownCell, after))
                {
                    cellsChanged.Add(cellKey);
                }

                corrected[index]![cell.Name] = after;
            }

            index++;
        }

        if (failed)
        {
            return null;
        }

        changed.AddRange(cellsChanged);
        return corrected;
    }

    private static (JsonNode? Value, string? Problem) Accept(JsonNode? before, JsonElement value, int maxTextLength)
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
                return text.Length > maxTextLength ? (null, $"At most {maxTextLength} characters.") : (JsonValue.Create(text), null);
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
