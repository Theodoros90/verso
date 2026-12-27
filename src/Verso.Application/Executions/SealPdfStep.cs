using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>The settings of a Seal PDF step (ADR 0085): which seal, an optional fixed reason and the file name.</summary>
public static class SealPdfStep
{
    public const string Success = "success";
    public const int MaxBytes = 25 * 1024 * 1024;
    public const int MaxReasonLength = 100;

    public static string Seal(JsonElement config) => Text(config, "seal");

    public static string Reason(JsonElement config) => Text(config, "reason");

    public static string FileName(JsonElement config) => Text(config, "fileName");

    /// <summary>Null when the reason can be used: fixed text, because it is kept in the publish audit and shown to every reader.</summary>
    public static string? ValidateReason(string reason) =>
        reason.Contains("{{", StringComparison.Ordinal) ? "The reason is fixed text: it can't hold {{fields}}."
        : reason.Any(char.IsControl) ? "The reason can't hold line breaks or control characters."
        : null;

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
