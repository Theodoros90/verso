using System.Globalization;
using System.Text.Json;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>One question of a Form submission step's form: what the person sees, where the answer goes in the run data, its type.</summary>
public sealed record FormField(string Label, string Path, string Type, bool Required, IReadOnlyList<string> Options);

/// <summary>
/// Settings and rules of the Form submission step (ADR 0043). A step with fields is a form that signed-in Operators and Admins fill in from the
/// workflow list; the run is submitted through the ordinary submit endpoint and this step checks the submitted data against the form. A step
/// without fields (every step saved before) passes the data on as before.
/// </summary>
public static class FormSubmissionStep
{
    public const string Failed = "failed";

    public const string AccessStaff = "staff";
    public const string AccessPortal = "portal-customers";

    public const string Text = "text";
    public const string Number = "number";
    public const string Date = "date";
    public const string YesNo = "yes-no";
    public const string Choice = "choice";

    /// <summary>The field types, with their labels in the designer.</summary>
    public static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>
    {
        [Text] = "Text",
        [Number] = "Number",
        [Date] = "Date",
        [YesNo] = "Yes / no",
        [Choice] = "Choice",
    };

    public const int MaxFields = 20;
    public const int MaxLabelLength = 100;
    public const int MaxOptionsText = 1000;
    public const int MaxOptions = 20;
    public const int MaxOptionLength = 100;

    /// <summary>Longest text answer.</summary>
    public const int MaxTextLength = 1000;

    private static readonly string[] ReservedSegments = ["__proto__", "constructor", "prototype"];

    /// <summary>The form's fields as saved (rows without a path are skipped); empty for a step without a form.</summary>
    public static IReadOnlyList<FormField> Fields(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("fields", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var fields = new List<FormField>();
        foreach (var row in list.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var path = Setting(row, "path");
            if (path.Length == 0)
            {
                continue;
            }

            var type = Setting(row, "type") is { Length: > 0 } t ? t : Text;
            var label = Setting(row, "label") is { Length: > 0 } l ? l : path;
            var required = row.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True;
            fields.Add(new FormField(label, path, type, required, type == Choice ? Options(Setting(row, "options")) : []));
        }

        return fields;
    }

    /// <summary>The access setting; a step saved without one is for signed-in staff.</summary>
    public static string Access(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("access", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : AccessStaff;

    /// <summary>The choices of a Choice field: comma-separated, trimmed, empty ones dropped.</summary>
    public static IReadOnlyList<string> Options(string text) =>
        [.. text.Split(',').Select(o => o.Trim()).Where(o => o.Length > 0)];

    /// <summary>The design-time problems of the form's fields, as (setting path, message); none when the form can be filled in.</summary>
    public static IEnumerable<(string Field, string Message)> Problems(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("fields", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var paths = new List<string>();
        var i = -1;
        foreach (var row in list.EnumerateArray())
        {
            i++;
            if (row.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var at = $"fields[{i}]";
            var path = Setting(row, "path");
            if (path.Length == 0)
            {
                yield return ($"{at}.path", "Enter the data path the answer goes under (for example customer.id).");
            }
            else if (!DataPath.IsValid(path))
            {
                yield return ($"{at}.path", "A data path is names of letters, digits and _ joined by dots (for example customer.id).");
            }
            else if (path.Split('.').Any(s => ReservedSegments.Contains(s, StringComparer.Ordinal)))
            {
                yield return ($"{at}.path", "This data path uses a reserved name.");
            }
            else if (paths.FirstOrDefault(p => p == path || p.StartsWith(path + ".", StringComparison.Ordinal) || path.StartsWith(p + ".", StringComparison.Ordinal)) is { } other)
            {
                yield return ($"{at}.path", other == path
                    ? "Two fields can't put their answers under the same data path."
                    : $"This data path overlaps '{other}': one answer would sit inside the other.");
            }
            else
            {
                paths.Add(path);
            }

            if (Setting(row, "label").Length == 0)
            {
                yield return ($"{at}.label", "Enter the label people see.");
            }

            if (Setting(row, "type") == Choice)
            {
                var options = Options(Setting(row, "options"));
                if (options.Count == 0)
                {
                    yield return ($"{at}.options", "List the choices, separated by commas.");
                }
                else if (options.Count > MaxOptions)
                {
                    yield return ($"{at}.options", $"At most {MaxOptions} choices.");
                }
                else if (options.Any(o => o.Length > MaxOptionLength))
                {
                    yield return ($"{at}.options", $"A choice can be at most {MaxOptionLength} characters.");
                }
                else if (options.Distinct(StringComparer.Ordinal).Count() != options.Count)
                {
                    yield return ($"{at}.options", "Each choice must be different.");
                }
            }
        }
    }

    /// <summary>
    /// What is wrong with the run data for this form, as (code, message, data path): a required answer missing, or an answer of the wrong type.
    /// Messages name the field, never the value. Empty when the data answers the form.
    /// </summary>
    public static IReadOnlyList<(string Code, string Message, string Field)> Check(JsonElement data, IReadOnlyList<FormField> fields)
    {
        var issues = new List<(string, string, string)>();
        foreach (var field in fields)
        {
            var name = $"'{field.Label}' ({field.Path})";
            if (!DataPath.TryResolve(data, field.Path, out var value) || (value.ValueKind == JsonValueKind.String && value.GetString()!.Trim().Length == 0))
            {
                if (field.Required)
                {
                    issues.Add(("form.answer_missing", $"{name} is required but has no answer.", field.Path));
                }

                continue;
            }

            var problem = field.Type switch
            {
                Number when value.ValueKind != JsonValueKind.Number => "must be a number",
                Date when value.ValueKind != JsonValueKind.String
                    || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => "must be a date (yyyy-MM-dd)",
                YesNo when value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) => "must be true or false",
                Choice when value.ValueKind != JsonValueKind.String => "must be one of the form's choices",
                Choice when !field.Options.Contains(value.GetString()!, StringComparer.Ordinal) => "must be one of the form's choices",
                Text when value.ValueKind != JsonValueKind.String => "must be text",
                Text when value.GetString()!.Length > MaxTextLength => $"must be at most {MaxTextLength} characters",
                _ => null,
            };
            if (problem is not null)
            {
                issues.Add(("form.answer_invalid", $"{name} {problem}.", field.Path));
            }
        }

        return issues;
    }

    private static string Setting(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
