using System.Text;
using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Deliver via API step (ADR 0041). An empty <c>connection</c> keeps the step simulated (every step saved before). No message
/// here contains a data value: only data paths and the names of rules.
/// </summary>
public static class DeliverApiStep
{
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string BodyDocument = "document";
    public const string BodyData = "data";
    public const string BodyDocumentAndData = "document-and-data";
    public const int DefaultMaxResponseKB = 64;
    public const int DefaultTimeoutSeconds = 30;

    public static readonly IReadOnlyDictionary<string, string> Bodies = new Dictionary<string, string>
    {
        [BodyDocument] = "The generated document",
        [BodyData] = "Data as JSON",
        [BodyDocumentAndData] = "Document and data as JSON",
    };

    public static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    public static int Number(JsonElement config, string name, int fallback) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    /// <summary>The API connection key, or empty for a simulated step.</summary>
    public static string Connection(JsonElement config) => Text(config, "connection");

    public static bool IsReal(JsonElement config) => Connection(config).Length > 0;

    /// <summary>The body kind; anything not known is the document (the default).</summary>
    public static string Body(JsonElement config) => Text(config, "body") is BodyData or BodyDocumentAndData ? Text(config, "body") : BodyDocument;

    public static bool NeedsDocument(string body) => body is BodyDocument or BodyDocumentAndData;

    public static bool SendsData(string body) => body is BodyData or BodyDocumentAndData;

    /// <summary>The header value, the same on every attempt of one step of one run and item: <c>verso-</c> + 32 hex of (execution, step, iteration).</summary>
    public static string IdempotencyKey(Guid executionId, string nodeId, int iteration) =>
        "verso-" + Documents.DocumentKeys.Sha256Hex(Encoding.UTF8.GetBytes($"deliver/{executionId:N}/{nodeId}/{iteration}"))[..32];
}
