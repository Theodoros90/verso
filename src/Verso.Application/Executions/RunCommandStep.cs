using System.Text.Json;
using Verso.Application.Workflows;

namespace Verso.Application.Executions;

/// <summary>
/// The Run command step (ADR 0052): runs one shared database command (a SELECT or a stored procedure that only reads, kept by an administrator) with values
/// from the run data. The step holds the command's key, the parameter lines and the result name; never SQL, a procedure's name or a connection.
/// </summary>
public static class RunCommandStep
{
    /// <summary>The kinds of command.</summary>
    public const string Query = "query";
    public const string Procedure = "procedure";

    public const string Found = "found";
    public const string NotFound = "not-found";
    public const string Failed = "failed";

    public static string Command(JsonElement config) => Text(config, "command").Trim();

    public static bool Uses(WorkflowNode node, string key) => node.Type == NodeCatalog.RunCommand && Command(node.Config) == key;

    /// <summary>Why the step's parameter lines don't give exactly the values the command needs; null when they do.</summary>
    public static string? ParameterProblem(JsonElement config, IReadOnlyList<string> needed)
    {
        var (mappings, problem) = DatabaseQueryStep.ParseParameters(Text(config, "parameters"));
        if (problem is not null)
        {
            return problem;
        }

        var given = mappings.Select(m => m.Name).ToList();
        return needed.FirstOrDefault(p => !given.Contains(p)) is { } missing ? $"The command needs '{missing}'. Choose the field of the data it comes from."
            : given.FirstOrDefault(p => !needed.Contains(p)) is { } extra ? $"The command has no parameter '{extra}'. Remove it."
            : null;
    }

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
