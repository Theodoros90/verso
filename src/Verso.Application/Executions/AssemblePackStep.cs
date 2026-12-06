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

    /// <summary>The Rejected code when the step's 'failed' output is not connected.</summary>
    public const string RejectedCode = "pack.invalid";

    /// <summary><see cref="ModeReal"/> only when the step says so; a step saved before ADR 0035 (no mode) is simulated.</summary>
    public static string Mode(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("mode", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() == ModeReal ? ModeReal : ModeSimulated;
}
