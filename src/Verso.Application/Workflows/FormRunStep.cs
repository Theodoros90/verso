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
    /// The form of each Form submission step for signed-in staff among the definition's inputs (ADR 0095) that has at least one field and whose settings
    /// can be filled in; empty when there is none (or the definition can't be read).
    /// </summary>
    public static IReadOnlyList<FormRunDto> ReadStaff(string definition, long ceilingBytes = Uploads.UploadRules.DefaultCeilingBytes) =>
        ReadAll(definition, FormSubmissionStep.AccessStaff, ceilingBytes);

    /// <summary>The form customers fill in through a personal link (ADR 0071): a workflow has at most one (<c>form.several_customer_forms</c>). Null when there is none.</summary>
    public static FormRunDto? ReadCustomer(string definition) =>
        ReadAll(definition, FormSubmissionStep.AccessPortal, Uploads.UploadRules.DefaultCeilingBytes) is [var form, ..] ? form : null;

    private static IReadOnlyList<FormRunDto> ReadAll(string definition, string access, long ceilingBytes)
    {
        List<WorkflowNode> steps;
        try
        {
            steps = [.. (WorkflowDefinitionParser.Parse(definition).Definition?.Nodes ?? []).Where(n => n.Type == NodeCatalog.FormSubmission && FormSubmissionStep.Access(n.Config) == access)];
        }
        catch (JsonException)
        {
            return [];
        }

        return [.. steps
            .Where(n => FormSubmissionStep.Fields(n.Config).Count > 0 && !FormSubmissionStep.Problems(n.Config).Any())
            .Select(n => new FormRunDto(Name(n), [.. FormSubmissionStep.Fields(n.Config).Select(f => Describe(f, ceilingBytes))], n.Id))];
    }

    private static string Name(WorkflowNode step) =>
        step.Config.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString()!.Trim() is { Length: > 0 } text ? text : step.Title;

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
