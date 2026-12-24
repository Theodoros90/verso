using System.Globalization;
using System.Text.Json;
using Verso.Rendering.Binding;
using Verso.Rendering.Layout;

namespace Verso.Application.Executions;

/// <summary>A field's "Show when" (ADR 0070): one rule on an earlier field, compared as ADR 0062 compares.</summary>
public sealed record FormCondition(string Field, string Op, string Value);

/// <summary>
/// One question of a Form submission step's form: what the person sees, where the answer goes in the run data, its type. <see cref="Section"/> names
/// the repeating section (a <c>list</c> field) it belongs to, its <see cref="Path"/> then being inside each item (ADR 0070).
/// </summary>
public sealed record FormField(string Label, string Path, string Type, bool Required, IReadOnlyList<string> Options)
{
    public string Section { get; init; } = "";

    /// <summary>Fewest and most items of a repeating section.</summary>
    public int Min { get; init; }

    public int Max { get; init; } = FormSubmissionStep.MaxItems;

    public FormCondition? Show { get; init; }

    /// <summary>Accepted file types of a file field, as the File upload step names them (PDF, PNG, ...); empty means PDF.</summary>
    public string Accept { get; init; } = "";

    /// <summary>Largest file of a file field: a File upload size key (1mb, 10mb, 25mb); empty means the ceiling.</summary>
    public string MaxSize { get; init; } = "";
}

/// <summary>A file answer as the step found it: the field, where it sits in the data (with item indexes), and the upload id it names.</summary>
public sealed record FormFileAnswer(FormField Field, string Path, Guid UploadId);

/// <summary>
/// Settings and rules of the Form submission step (ADR 0043, 0070, 0071). A step with fields is a form; the step checks the submitted data against it.
/// A step without fields (every step saved before ADR 0043) passes the data on as before.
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
    public const string List = "list";
    public const string File = "file";

    /// <summary>The field types, with their labels in the designer.</summary>
    public static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>
    {
        [Text] = "Text",
        [Number] = "Number",
        [Date] = "Date",
        [YesNo] = "Yes / no",
        [Choice] = "Choice",
        [List] = "Repeating section",
        [File] = "File (staff forms only)",
    };

    /// <summary>"Show when" comparisons (ADR 0062's operators), with their labels in the designer.</summary>
    public static readonly IReadOnlyDictionary<string, string> ShowOps = new Dictionary<string, string>
    {
        ["equals"] = "equals",
        ["not-equals"] = "does not equal",
        ["filled"] = "is filled in",
        ["empty"] = "is empty",
        ["greater"] = "is greater than",
        ["greater-or-equal"] = "is at least",
        ["less"] = "is less than",
        ["less-or-equal"] = "is at most",
    };

    private static readonly Dictionary<string, ConditionOp> OpValues = new(StringComparer.Ordinal)
    {
        ["equals"] = ConditionOp.Is,
        ["not-equals"] = ConditionOp.IsNot,
        ["filled"] = ConditionOp.Filled,
        ["empty"] = ConditionOp.Empty,
        ["greater"] = ConditionOp.Greater,
        ["greater-or-equal"] = ConditionOp.GreaterOrEqual,
        ["less"] = ConditionOp.Less,
        ["less-or-equal"] = ConditionOp.LessOrEqual,
    };

    public const int MaxFields = 40;
    public const int MaxLabelLength = 100;
    public const int MaxOptionsText = 1000;
    public const int MaxOptions = 20;
    public const int MaxOptionLength = 100;
    public const int MaxSections = 5;
    public const int MaxItems = 50;
    public const int MaxShowValueLength = 200;

    /// <summary>Most files one submission may attach (ADR 0070).</summary>
    public const int MaxFiles = 10;

    /// <summary>Longest text answer.</summary>
    public const int MaxTextLength = 1000;

    /// <summary>Where a customer form's run gets the link's carried values (ADR 0071); no field may use it.</summary>
    public const string RequestField = "formRequest";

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
            var showField = Setting(row, "showField");
            fields.Add(new FormField(label, path, type, required, type == Choice ? Options(Setting(row, "options")) : [])
            {
                Section = type == List ? "" : Setting(row, "section"),
                Min = type == List ? Math.Max(Integer(row, "min") ?? 0, required ? 1 : 0) : 0,
                Max = type == List ? Integer(row, "max") ?? MaxItems : MaxItems,
                Show = showField.Length == 0 ? null : new FormCondition(showField, Setting(row, "showOp") is { Length: > 0 } op ? op : "equals", Setting(row, "showValue")),
                Accept = type == File ? Setting(row, "accept") : "",
                MaxSize = type == File ? Setting(row, "maxSize") : "",
            });
        }

        return fields;
    }

    /// <summary>The access setting; a step saved without one is for signed-in staff.</summary>
    public static string Access(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("access", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : AccessStaff;

    /// <summary>The choices of a Choice field: comma-separated, trimmed, empty ones dropped.</summary>
    public static IReadOnlyList<string> Options(string text) =>
        [.. text.Split(',').Select(o => o.Trim()).Where(o => o.Length > 0)];

    /// <summary>The upload types a file field accepts (PDF when the setting is empty).</summary>
    public static IReadOnlyList<Uploads.UploadType> FileTypes(FormField field) =>
        Uploads.UploadRules.ParseAccept(field.Accept.Length == 0 ? "PDF" : field.Accept);

    /// <summary>The key a file field is named by in the form-files endpoint: its path, or <c>section.path</c> inside a repeating section.</summary>
    public static string FileKey(FormField field) => field.Section.Length == 0 ? field.Path : $"{field.Section}.{field.Path}";

    /// <summary>The design-time problems of the form's fields, as (setting path, message); none when the form can be filled in.</summary>
    public static IEnumerable<(string Field, string Message)> Problems(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("fields", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var portal = Access(config) == AccessPortal;
        var topPaths = new List<string>();
        var sectionPaths = new Dictionary<string, List<string>>(StringComparer.Ordinal); // section → its fields' paths so far
        var earlier = new List<(string Section, string Path, string Type)>();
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
            var type = Setting(row, "type") is { Length: > 0 } t ? t : Text;
            var section = type == List ? "" : Setting(row, "section");

            if (!Types.ContainsKey(type))
            {
                yield return ($"{at}.type", "Choose a field type.");
            }

            if (section.Length > 0 && !sectionPaths.ContainsKey(section))
            {
                yield return ($"{at}.section", earlier.Any(e => e.Path == section && e.Section.Length == 0)
                    ? $"'{section}' is not a repeating section."
                    : $"Add the repeating section '{section}' above this field.");
            }

            var siblings = section.Length > 0 && sectionPaths.TryGetValue(section, out var inSection) ? inSection : topPaths;
            var pathProblem = PathProblem(path, siblings);
            if (pathProblem is not null)
            {
                yield return ($"{at}.path", pathProblem);
            }
            else if (portal && section.Length == 0 && path.Split('.')[0] == RequestField)
            {
                yield return ($"{at}.path", $"'{RequestField}' is reserved for the values the form link carries.");
            }
            else
            {
                siblings.Add(path);
            }

            if (Setting(row, "label").Length == 0)
            {
                yield return ($"{at}.label", "Enter the label people see.");
            }

            switch (type)
            {
                case Choice:
                    if (ChoiceProblem(Options(Setting(row, "options"))) is { } choice)
                    {
                        yield return ($"{at}.options", choice);
                    }

                    break;

                case List:
                    if (sectionPaths.Count >= MaxSections)
                    {
                        yield return ($"{at}.type", $"A form can have at most {MaxSections} repeating sections.");
                    }
                    else if (pathProblem is null && path.Length > 0)
                    {
                        sectionPaths[path] = [];
                    }

                    var min = Integer(row, "min") ?? 0;
                    var max = Integer(row, "max") ?? MaxItems;
                    if (min is < 0 or > MaxItems)
                    {
                        yield return ($"{at}.min", $"The fewest items is a number from 0 to {MaxItems}.");
                    }

                    if (max is < 1 or > MaxItems)
                    {
                        yield return ($"{at}.max", $"The most items is a number from 1 to {MaxItems}.");
                    }
                    else if (max < min)
                    {
                        yield return ($"{at}.max", "The most items can't be fewer than the fewest.");
                    }

                    break;

                case File:
                    if (portal)
                    {
                        yield return ($"{at}.type", "A customer form can't ask for files: Verso doesn't scan files for malware.");
                    }

                    if (Setting(row, "accept") is { Length: > 0 } accept && Uploads.UploadRules.ValidateAccept(accept) is { } acceptProblem)
                    {
                        yield return ($"{at}.accept", acceptProblem);
                    }
                    else if (Setting(row, "accept") is { Length: > 0 } zipAccept && Enum.GetValues<Ingestion.ArchiveFormat>().Any(a => Uploads.UploadRules.AcceptsArchive(Uploads.UploadRules.ParseAccept(zipAccept), a)))
                    {
                        yield return ($"{at}.accept", "A form's file field can't take an archive (ZIP, 7Z, RAR): list the types of the files themselves."); // ADR 0072 and addendum 1
                    }

                    if (Setting(row, "maxSize") is { Length: > 0 } size && size is not ("1mb" or "10mb" or "25mb"))
                    {
                        yield return ($"{at}.maxSize", "Choose 1 MB, 10 MB or 25 MB.");
                    }

                    break;
            }

            if (Setting(row, "showField") is { Length: > 0 } showField)
            {
                if (ShowProblem(showField, Setting(row, "showOp"), Setting(row, "showValue"), section, earlier) is { } problem)
                {
                    yield return ($"{at}.{problem.Setting}", problem.Message);
                }
            }

            if (path.Length > 0)
            {
                earlier.Add((section, path, type));
            }
        }
    }

    private static string? PathProblem(string path, List<string> siblings)
    {
        if (path.Length == 0)
        {
            return "Enter the data path the answer goes under (for example customer.id).";
        }

        if (!DataPath.IsValid(path))
        {
            return "A data path is names of letters, digits and _ joined by dots (for example customer.id).";
        }

        if (path.Split('.').Any(s => ReservedSegments.Contains(s, StringComparer.Ordinal)))
        {
            return "This data path uses a reserved name.";
        }

        if (siblings.FirstOrDefault(p => p == path || p.StartsWith(path + ".", StringComparison.Ordinal) || path.StartsWith(p + ".", StringComparison.Ordinal)) is { } other)
        {
            return other == path
                ? "Two fields can't put their answers under the same data path."
                : $"This data path overlaps '{other}': one answer would sit inside the other.";
        }

        return null;
    }

    private static string? ChoiceProblem(IReadOnlyList<string> options) =>
        options.Count == 0 ? "List the choices, separated by commas."
        : options.Count > MaxOptions ? $"At most {MaxOptions} choices."
        : options.Any(o => o.Length > MaxOptionLength) ? $"A choice can be at most {MaxOptionLength} characters."
        : options.Distinct(StringComparer.Ordinal).Count() != options.Count ? "Each choice must be different."
        : null;

    private static (string Setting, string Message)? ShowProblem(string showField, string op, string value, string section, List<(string Section, string Path, string Type)> earlier)
    {
        // A field of the same section (compared within the item) first, then one outside any section.
        var target = earlier.FirstOrDefault(e => section.Length > 0 && e.Section == section && e.Path == showField);
        if (target.Path is null)
        {
            target = earlier.FirstOrDefault(e => e.Section.Length == 0 && e.Path == showField);
        }

        if (target.Path is null)
        {
            return ("showField", earlier.Any(e => e.Path == showField)
                ? "Show when can only use a field of the same repeating section or one outside any section."
                : $"Show when needs an earlier field of this form: '{showField}' is not one.");
        }

        if (target.Type is List or File)
        {
            return ("showField", "Show when can't use a repeating section or a file field.");
        }

        var opKey = op.Length == 0 ? "equals" : op;
        if (!OpValues.TryGetValue(opKey, out var condition))
        {
            return ("showOp", "Choose how to compare.");
        }

        if (condition is not (ConditionOp.Filled or ConditionOp.Empty))
        {
            if (value.Length == 0)
            {
                return ("showValue", "Enter the value to compare with.");
            }

            if (value.Length > MaxShowValueLength)
            {
                return ("showValue", $"At most {MaxShowValueLength} characters.");
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="field"/> is asked, given the answers: its rule compared within <paramref name="item"/> when it names a field of the same
    /// section, otherwise against the whole data. A field without a rule always is.
    /// </summary>
    public static bool Shows(FormField field, IReadOnlyList<FormField> fields, JsonElement data, JsonElement? item = null)
    {
        if (field.Show is not { } show || !OpValues.TryGetValue(show.Op, out var op))
        {
            return true;
        }

        var scope = item is { } inItem && fields.Any(f => f.Section == field.Section && field.Section.Length > 0 && f.Path == show.Field) ? inItem : data;
        if (DataPath.TryResolve(scope, show.Field, out var value) && value.ValueKind == JsonValueKind.Null)
        {
            return op == ConditionOp.Empty || op == ConditionOp.IsNot; // null is no answer
        }

        return ShowConditions.Holds(new ConditionRule(show.Field, op, show.Value), scope);
    }

    /// <summary>
    /// What is wrong with the run data for this form, as (code, message, data path): a required answer missing, an answer of the wrong type, or an
    /// answer to a field that isn't asked. Messages name the field, never the value. Empty when the data answers the form.
    /// </summary>
    public static IReadOnlyList<(string Code, string Message, string Field)> Check(JsonElement data, IReadOnlyList<FormField> fields)
    {
        var issues = new List<(string, string, string)>();
        var files = 0;
        foreach (var field in fields.Where(f => f.Section.Length == 0))
        {
            var name = $"'{field.Label}' ({field.Path})";
            var found = DataPath.TryResolve(data, field.Path, out var value) && !IsBlank(value);
            if (!Shows(field, fields, data))
            {
                if (found)
                {
                    issues.Add(("form.answer_unexpected", $"{name} is not asked with these answers, so it must have no answer.", field.Path));
                }

                continue;
            }

            if (field.Type == List)
            {
                CheckList(field, found ? value : (JsonElement?)null, data, fields, issues, ref files);
            }
            else
            {
                CheckValue(field, found ? value : null, name, field.Path, issues, ref files);
            }
        }

        if (files > MaxFiles)
        {
            issues.Add(("form.answer_invalid", $"A form can attach at most {MaxFiles} files.", ""));
        }

        return issues;
    }

    private static void CheckList(FormField list, JsonElement? value, JsonElement data, IReadOnlyList<FormField> fields, List<(string, string, string)> issues, ref int files)
    {
        var name = $"'{list.Label}' ({list.Path})";
        if (value is null)
        {
            if (list.Min > 0)
            {
                issues.Add(("form.answer_missing", $"{name} needs at least {list.Min} item{(list.Min == 1 ? "" : "s")}.", list.Path));
            }

            return;
        }

        if (value.Value.ValueKind != JsonValueKind.Array || value.Value.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.Object))
        {
            issues.Add(("form.answer_invalid", $"{name} must be a list of items.", list.Path));
            return;
        }

        var count = value.Value.GetArrayLength();
        if (count < list.Min)
        {
            issues.Add(("form.answer_missing", $"{name} needs at least {list.Min} item{(list.Min == 1 ? "" : "s")}.", list.Path));
        }
        else if (count > list.Max)
        {
            issues.Add(("form.answer_invalid", $"{name} can have at most {list.Max} item{(list.Max == 1 ? "" : "s")}.", list.Path));
        }

        var children = fields.Where(f => f.Section == list.Path).ToList();
        var index = 0;
        foreach (var item in value.Value.EnumerateArray())
        {
            foreach (var child in children)
            {
                var at = $"{list.Path}[{index}].{child.Path}";
                var childName = $"'{child.Label}' (item {index + 1} of '{list.Label}')";
                var found = DataPath.TryResolve(item, child.Path, out var answer) && !IsBlank(answer);
                if (!Shows(child, fields, data, item))
                {
                    if (found)
                    {
                        issues.Add(("form.answer_unexpected", $"{childName} is not asked with these answers, so it must have no answer.", at));
                    }

                    continue;
                }

                CheckValue(child, found ? answer : null, childName, at, issues, ref files);
            }

            index++;
        }
    }

    private static void CheckValue(FormField field, JsonElement? found, string name, string at, List<(string, string, string)> issues, ref int files)
    {
        if (found is not { } value)
        {
            if (field.Required)
            {
                issues.Add(("form.answer_missing", $"{name} is required but has no answer.", at));
            }

            return;
        }

        if (field.Type == File)
        {
            files++;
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
            File when UploadId(value) is null => "must be a file uploaded for this form",
            _ => null,
        };
        if (problem is not null)
        {
            issues.Add(("form.answer_invalid", $"{name} {problem}.", at));
        }
    }

    /// <summary>
    /// The file answers of data that passed <see cref="Check"/>, in form order (each item of a section in turn): the files the step takes into the run.
    /// </summary>
    public static IReadOnlyList<FormFileAnswer> FileAnswers(JsonElement data, IReadOnlyList<FormField> fields)
    {
        var answers = new List<FormFileAnswer>();
        foreach (var field in fields.Where(f => f.Section.Length == 0 && Shows(f, fields, data)))
        {
            if (!DataPath.TryResolve(data, field.Path, out var value))
            {
                continue;
            }

            if (field.Type == File && UploadId(value) is { } id)
            {
                answers.Add(new FormFileAnswer(field, field.Path, id));
            }
            else if (field.Type == List && value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    foreach (var child in fields.Where(f => f.Section == field.Path && f.Type == File && Shows(f, fields, data, item)))
                    {
                        if (DataPath.TryResolve(item, child.Path, out var file) && UploadId(file) is { } childId)
                        {
                            answers.Add(new FormFileAnswer(child, $"{field.Path}[{index}].{child.Path}", childId));
                        }
                    }

                    index++;
                }
            }
        }

        return answers;
    }

    /// <summary>The upload id of a file answer <c>{ "id": "&lt;guid&gt;", ... }</c>, or null.</summary>
    public static Guid? UploadId(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var guid)
            ? guid
            : null;

    private static bool IsBlank(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null || (value.ValueKind == JsonValueKind.String && value.GetString()!.Trim().Length == 0);

    private static int? Integer(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n
        : o.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String && int.TryParse(s.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;

    private static string Setting(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
