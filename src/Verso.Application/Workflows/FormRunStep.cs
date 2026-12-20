using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.Application.Workflows;

/// <summary>One question of the form the Fill in form… dialog shows.</summary>
public sealed record FormRunFieldDto(string Label, string Path, string Type, bool Required, IReadOnlyList<string> Options);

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
    public static FormRunDto? Read(string definition)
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

        if (trigger is null || FormSubmissionStep.Access(trigger.Config) != FormSubmissionStep.AccessStaff)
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
        return new FormRunDto(name, [.. fields.Select(f => new FormRunFieldDto(f.Label, f.Path, f.Type, f.Required, f.Options))], trigger.Id);
    }
}
