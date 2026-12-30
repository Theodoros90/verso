using System.Text.Json;

namespace Verso.Application.Workflows;

/// <summary>What the Run button asks for: the Manual trigger's question (null: nothing is asked), the data path the typed value goes under, the step's node id, sent as the submission's <c>start</c> (ADR 0055), and its title.</summary>
public sealed record ManualRunDto(string? Ask, string Field, string Start, string Title);

/// <summary>
/// The Manual trigger (2026-12-06): Operators and Admins start a run from the workflow list, typing the one value the step asks for. The run is submitted
/// through the ordinary submit endpoint, with the value as text under <see cref="ManualRunDto.Field"/>.
/// </summary>
public static class ManualRunStep
{
    /// <summary>Where the value goes when the step names no field.</summary>
    public const string DefaultField = "input";

    /// <summary>The Run button's settings for each Manual trigger among the definition's inputs (ADR 0095); empty when there is none (or it can't be read).</summary>
    public static IReadOnlyList<ManualRunDto> Read(string definition)
    {
        try
        {
            return [.. (WorkflowDefinitionParser.Parse(definition).Definition?.Nodes ?? [])
                .Where(n => n.Type == NodeCatalog.ManualTrigger)
                .Select(n => new ManualRunDto(Text(n, "ask"), Text(n, "field") ?? DefaultField, n.Id, n.Title))];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Text(WorkflowNode node, string name) =>
        node.Config.ValueKind == JsonValueKind.Object && node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString()!.Trim() is { Length: > 0 } text ? text : null;
}
