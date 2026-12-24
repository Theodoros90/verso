using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.Application.Workflows;

/// <summary>
/// One question of the form the Fill in form… dialog (or the customer page, ADR 0071) shows. ADR 0070 adds the repeating section a field belongs to
/// (<see cref="Section"/>, its path then inside each item), a section's fewest and most items, the field's "Show when" (one earlier field, an operator and
/// a value; empty when always shown), and a file field's accepted extensions (with the dot) and largest file.
/// </summary>
public sealed record FormRunFieldDto(
    string Label, string Path, string Type, bool Required, IReadOnlyList<string> Options,
    string Section, int Min, int Max, string ShowField, string ShowOp, string ShowValue, IReadOnlyList<string> Accept, long MaxBytes);

/// <summary>The form the Fill in form… dialog shows: the step's form name and its fields, and the step's node id, sent as the submission's <c>start</c> (ADR 0055).</summary>
public sealed record FormRunDto(string Name, IReadOnlyList<FormRunFieldDto> Fields, string Start);

/// <summary>
/// The Form submission step (ADR 0043): Operators and Admins fill in the step's form from the workflow list. The run is submitted through the
/// ordinary submit endpoint, each answer under its field's data path, and the step checks the data against the form.
/// </summary>
public static class FormRunStep
{
    /// <summary>
    /// The form when one of the definition's inputs is a Form submission step for signed-in staff that has at least one field whose settings can be
    /// filled in; null otherwise (or when the definition can't be read).
    /// </summary>
    public static FormRunDto? Read(string definition, long ceilingBytes = Uploads.UploadRules.DefaultCeilingBytes) =>
        Read(definition, FormSubmissionStep.AccessStaff, ceilingBytes);

    /// <summary>The form of a definition whose Form submission input has <paramref name="access"/> and usable fields; null otherwise.</summary>
    public static FormRunDto? Read(string definition, string access, long ceilingBytes = Uploads.UploadRules.DefaultCeilingBytes)
    {
        WorkflowNode? trigger;
        try
        {
            trigger = WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => n.Type == NodeCatalog.FormSubmission); // one of its inputs (ADR 0055)
        }
        catch (JsonException)
        {
            return null;
        }

        if (trigger is null || FormSubmissionStep.Access(trigger.Config) != access)
        {
            return null;
        }

        var fields = FormSubmissionStep.Fields(trigger.Config);
        if (fields.Count == 0 || FormSubmissionStep.Problems(trigger.Config).Any())
        {
            return null;
        }

        var name = trigger.Config.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString()!.Trim() is { Length: > 0 } text
            ? text
            : trigger.Title;
        return new FormRunDto(name, [.. fields.Select(f => Describe(f, ceilingBytes))], trigger.Id);
    }

    private static FormRunFieldDto Describe(FormField f, long ceilingBytes)
    {
        var isFile = f.Type == FormSubmissionStep.File;
        var isList = f.Type == FormSubmissionStep.List;
        return new FormRunFieldDto(
            f.Label, f.Path, f.Type, f.Required, f.Options,
            f.Section, isList ? f.Min : 0, isList ? f.Max : 0,
            f.Show?.Field ?? "", f.Show?.Op ?? "", f.Show?.Value ?? "",
            isFile ? [.. FormSubmissionStep.FileTypes(f).SelectMany(t => Extensions(t.Extension))] : [],
            isFile ? Uploads.UploadRules.MaxBytes(f.MaxSize, ceilingBytes) : 0);
    }

    /// <summary>The extensions a type is accepted under: JPG also as .jpeg, TIFF also as .tiff (as the upload dialog of ADR 0023).</summary>
    private static IEnumerable<string> Extensions(string extension)
    {
        yield return extension;
        if (extension == ".jpg")
        {
            yield return ".jpeg";
        }
        else if (extension == Uploads.UploadRules.TiffExtension)
        {
            yield return ".tiff";
        }
    }
}
