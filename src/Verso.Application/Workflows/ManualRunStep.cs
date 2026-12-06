using System.Text.Json;

namespace Verso.Application.Workflows;

/// <summary>What the Run button asks for: the Manual trigger's question (null: nothing is asked) and the data path the typed value goes under.</summary>
public sealed record ManualRunDto(string? Ask, string Field);

/// <summary>
/// The Manual trigger (2026-12-06): Operators and Admins start a run from the workflow list, typing the one value the step asks for. The run is submitted
/// through the ordinary submit endpoint, with the value as text under <see cref="ManualRunDto.Field"/>.
/// </summary>
public static class ManualRunStep
{
    /// <summary>Where the value goes when the step names no field.</summary>
    public const string DefaultField = "input";

    /// <summary>The Run button's settings when the definition starts with a Manual trigger; null otherwise (or when it can't be read).</summary>
    public static ManualRunDto? Read(string definition)
    {
        WorkflowNode? trigger;
        try
        {
            trigger = WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => NodeCatalog.Find(n.Type)?.Category == "input");
        }
        catch (JsonException)
        {
            return null;
        }

        if (trigger is null || trigger.Type != NodeCatalog.ManualTrigger)
        {
            return null;
        }

        string? Text(string name) =>
            trigger.Config.ValueKind == JsonValueKind.Object && trigger.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString()!.Trim() is { Length: > 0 } text ? text : null;
        return new ManualRunDto(Text("ask"), Text("field") ?? DefaultField);
    }
}
