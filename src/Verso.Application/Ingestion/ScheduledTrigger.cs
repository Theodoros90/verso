using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;

namespace Verso.Application.Ingestion;

/// <summary>The settings of an enabled Scheduled trigger (ADR 0026). A step that isn't enabled stays simulated.</summary>
public sealed record ScheduledTriggerSettings(string Cron, string TimeZone, string Data)
{
    public const int MaxDataChars = 4000;

    /// <summary>The key the run data reserves for the fire time.</summary>
    public const string ReservedKey = "schedule";

    /// <summary>The cron and the time zone as one text, so the Worker sees when a published schedule changed.</summary>
    public string Schedule => $"{Cron} | {TimeZone}";

    /// <summary>Null when the step isn't switched on (simulated: runs are submitted to the API).</summary>
    public static ScheduledTriggerSettings? Parse(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object
            || !config.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True)
        {
            return null;
        }

        return new ScheduledTriggerSettings(Text(config, "cron") ?? "", Text(config, "tz") is { Length: > 0 } tz ? tz : "UTC", Text(config, "data") ?? "");
    }

    /// <summary>The starting data as an object, or the reason it can't be one (an empty text is an empty object).</summary>
    public static (JsonObject? Data, string? Problem) ParseData(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (new JsonObject(), null);
        }

        if (text.Length > MaxDataChars)
        {
            return (null, $"At most {MaxDataChars:N0} characters.");
        }

        try
        {
            if (JsonNode.Parse(text) is not JsonObject obj)
            {
                return (null, "The starting data must be a JSON object.");
            }

            return obj.ContainsKey(ReservedKey)
                ? (null, $"The key \"{ReservedKey}\" is reserved: the run puts the time it fired there.")
                : (obj, null);
        }
        catch (JsonException)
        {
            return (null, "The starting data must be valid JSON.");
        }
    }

    private static string? Text(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
}

/// <summary>The Worker's Scheduled trigger settings (section <c>ScheduledTrigger</c>).</summary>
public sealed class ScheduledTriggerOptions
{
    public const string Section = "ScheduledTrigger";

    /// <summary>After a fire whose run could not be started, the next try comes this much later (never after the next scheduled time); never below ten seconds.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a Worker holds a workflow it is firing; after that another Worker may fire it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan EffectiveRetryInterval => RetryInterval < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : RetryInterval;
}

/// <summary>The identity recorded on runs started by a Scheduled trigger.</summary>
public sealed class ScheduledTriggerUser : ICurrentUser
{
    public const string ActorId = "verso.scheduled-trigger";
    public const string ActorName = "Scheduled trigger";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>Run keys of the Scheduled trigger.</summary>
public static class ScheduledTriggerKeys
{
    public const string RunKeyPrefix = "sched:";

    /// <summary><c>sched:</c> and the scheduled time in UTC as <c>yyyyMMddHHmm</c>: the same time never starts a second run of a workflow.</summary>
    public static string RunKey(DateTimeOffset scheduledFor) =>
        RunKeyPrefix + scheduledFor.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
}

internal static class ScheduledTriggerNodes
{
    /// <summary>The Scheduled trigger of a published definition, or null.</summary>
    public static WorkflowNode? StartStep(string definition) =>
        WorkflowDefinitionParser.Parse(definition).Definition?.Nodes.FirstOrDefault(n => n.Type == NodeCatalog.ScheduledTrigger);
}
