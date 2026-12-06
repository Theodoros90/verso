using System.Text;
using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>Settings and rules of the Wait for event step (ADR 0036).</summary>
public static class WaitEventStep
{
    public const string ModeSimulated = "simulated";
    public const string ModeReal = "real";

    public const string Received = "received";
    public const string TimedOut = "timeout";
    public const string Failed = "failed";

    /// <summary>Where the event's data goes in the run data when the step names nothing.</summary>
    public const string DefaultResultName = "event";

    /// <summary>Largest event data (its JSON text, UTF-8).</summary>
    public const int MaxDataBytes = 16 * 1024;

    /// <summary>Largest key text an event may carry.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>How long resolved waits are kept before the Worker removes them.</summary>
    public static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(7);

    /// <summary><see cref="ModeReal"/> only when the step says so; a step saved before ADR 0036 (no mode) is simulated.</summary>
    public static string Mode(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("mode", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() == ModeReal ? ModeReal : ModeSimulated;

    /// <summary>
    /// The fingerprint a wait and an event are matched by: the Deduplicate canonical form (ADR 0033), hashed. Null for null, a list or a group, and for
    /// text longer than <see cref="MaxKeyLength"/> (an event can't carry it, so a run waiting for it could never be matched).
    /// </summary>
    public static string? KeyHash(JsonElement value) =>
        !IsTooLong(value) && DeduplicateStep.Canonical(value) is { } canonical ? DeduplicateStep.Hash(canonical) : null;

    /// <summary>Text longer than <see cref="MaxKeyLength"/>.</summary>
    public static bool IsTooLong(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString()!.Length > MaxKeyLength;

    /// <summary>The Maximum wait setting as a time span (7 days for an unknown value).</summary>
    public static TimeSpan MaxWait(string key) => key switch
    {
        "1h" => TimeSpan.FromHours(1),
        "24h" => TimeSpan.FromHours(24),
        "30d" => TimeSpan.FromDays(30),
        _ => TimeSpan.FromDays(7),
    };

    /// <summary>Why an event's data can't be kept (not an object, or larger than <see cref="MaxDataBytes"/>); null when it can.</summary>
    public static string? DataProblem(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return "The event data must be a JSON object.";
        }

        return Encoding.UTF8.GetByteCount(data.GetRawText()) > MaxDataBytes ? $"The event data must be at most {MaxDataBytes / 1024} KB." : null;
    }
}
