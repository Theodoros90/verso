using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>
/// The Deduplicate step (ADR 0033): whether it checks for real, the canonical text of a key value and its SHA-256 fingerprint (the only thing ever
/// stored), and how long an across-runs key is remembered. The value itself is never stored, logged or put in a step result.
/// </summary>
public static class DeduplicateStep
{
    public const string ModeSimulated = "simulated";
    public const string ModeReal = "real";
    public const string ScopeBatch = "current-batch";
    public const string ScopeAcrossRuns = "across-runs";

    /// <summary>How long a key of the current batch is kept at most (it is released when its run finishes).</summary>
    public static readonly TimeSpan BatchExpiry = TimeSpan.FromDays(1);

    /// <summary>real, or simulated (also for every step saved before ADR 0033, which has no mode).</summary>
    public static string Mode(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("mode", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() == ModeReal ? ModeReal : ModeSimulated;

    /// <summary>
    /// The value's canonical text: a string exactly (case and spaces kept) as <c>s:</c>, a number by its JSON text as <c>n:</c>, true / false as
    /// <c>b:</c>. Null for anything else (missing, null, an object or a list).
    /// </summary>
    public static string? Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "s:" + value.GetString(),
        JsonValueKind.Number => "n:" + value.GetRawText(),
        JsonValueKind.True => "b:true",
        JsonValueKind.False => "b:false",
        _ => null,
    };

    /// <summary>Lower-case SHA-256 hex (64 characters) of the canonical text, UTF-8.</summary>
    public static string Hash(string canonical) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    /// <summary>The "Remember for" choice: 1d, 7d, 30d or 90d; anything else 30 days.</summary>
    public static TimeSpan Retention(string key) => key switch
    {
        "1d" => TimeSpan.FromDays(1),
        "7d" => TimeSpan.FromDays(7),
        "90d" => TimeSpan.FromDays(90),
        _ => TimeSpan.FromDays(30),
    };
}
