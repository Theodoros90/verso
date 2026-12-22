using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>Settings and limits of the Assemble document pack step (ADR 0035).</summary>
public static class AssemblePackStep
{
    public const string ModeSimulated = "simulated";
    public const string ModeReal = "real";

    /// <summary>Most files one pack holds.</summary>
    public const int MaxParts = 20;

    /// <summary>Most bytes of all the files of one pack together.</summary>
    public const long MaxBytes = 50L * 1024 * 1024;

    /// <summary>Which documents a real pack gathers (ADR 0061): this loop item's (the default, and every step saved before) or every document of the run.</summary>
    public const string ScopeItem = "item";
    public const string ScopeRun = "run";

    /// <summary>Most files a pack of the whole run holds: as many as a For each has items.</summary>
    public const int MaxPartsRun = ForEach.MaxItems;

    public static bool WholeRun(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("scope", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == ScopeRun;

    /// <summary>The Rejected code when the step's 'failed' output is not connected.</summary>
    public const string RejectedCode = "pack.invalid";

    /// <summary><see cref="ModeReal"/> only when the step says so; a step saved before ADR 0035 (no mode) is simulated.</summary>
    public static string Mode(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("mode", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() == ModeReal ? ModeReal : ModeSimulated;
}
