using System.Text;
using System.Text.Json;
using Verso.Application.Documents;

namespace Verso.Application.Executions;

/// <summary>The settings of the Print document step (ADR 0084), and how they are said in IPP.</summary>
public static class PrintDocumentStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const string PrinterDefault = "printer-default";
    public const string WaitAccepted = "accepted";
    public const string WaitCompleted = "completed";
    public const string OneSided = "one-sided";
    public const string LongEdge = "long-edge";
    public const int MaxCopies = 10;
    public const int MaxTrayLength = 100;
    public const int MaxHours = 72;
    public const int DefaultHours = 24;
    public const int MaxDocumentBytes = 25 * 1024 * 1024;

    /// <summary>A tray by the printer's own name (an IPP keyword or name), or empty.</summary>
    public const string TrayPattern = "^[A-Za-z0-9 ._-]*$";

    public static readonly IReadOnlyDictionary<string, string> Sides = new Dictionary<string, string>
    {
        [OneSided] = "One side",
        [LongEdge] = "Both sides, turned on the long edge",
        ["short-edge"] = "Both sides, turned on the short edge",
    };

    public static readonly IReadOnlyDictionary<string, string> Papers = new Dictionary<string, string>
    {
        [PrinterDefault] = "The printer's default", ["a4"] = "A4", ["a3"] = "A3", ["a5"] = "A5", ["letter"] = "Letter",
    };

    public static readonly IReadOnlyDictionary<string, string> Colors = new Dictionary<string, string>
    {
        [PrinterDefault] = "The printer's default", ["color"] = "Colour", ["monochrome"] = "Black and white",
    };

    public static readonly IReadOnlyDictionary<string, string> Waits = new Dictionary<string, string>
    {
        [WaitAccepted] = "The printer accepts the job", [WaitCompleted] = "The printer says the job is finished",
    };

    /// <summary>Verso's sides as IPP <c>sides</c> keywords.</summary>
    public static readonly IReadOnlyDictionary<string, string> IppSides = new Dictionary<string, string>
    {
        [OneSided] = "one-sided", [LongEdge] = "two-sided-long-edge", ["short-edge"] = "two-sided-short-edge",
    };

    /// <summary>Verso's papers as IPP media names, with their size in hundredths of a millimetre.</summary>
    public static readonly IReadOnlyDictionary<string, (string Name, int Width, int Height)> IppPapers = new Dictionary<string, (string, int, int)>
    {
        ["a4"] = ("iso_a4_210x297mm", 21000, 29700),
        ["a3"] = ("iso_a3_297x420mm", 29700, 42000),
        ["a5"] = ("iso_a5_148x210mm", 14800, 21000),
        ["letter"] = ("na_letter_8.5x11in", 21590, 27940),
    };

    public static string Connection(JsonElement config) => Text(config, "connection").Trim();

    public static string Tray(JsonElement config) => Text(config, "tray").Trim();

    public static int Copies(JsonElement config) => Math.Clamp(Number(config, "copies", 1), 1, MaxCopies);

    public static string Side(JsonElement config) => Choice(config, "sides", Sides, LongEdge);

    public static string Paper(JsonElement config) => Choice(config, "paper", Papers, PrinterDefault);

    public static string Color(JsonElement config) => Choice(config, "color", Colors, PrinterDefault);

    public static string WaitFor(JsonElement config) => Choice(config, "waitFor", Waits, WaitAccepted);

    public static int GiveUpAfterHours(JsonElement config) => Math.Clamp(Number(config, "giveUpAfterHours", DefaultHours), 1, MaxHours);

    /// <summary>The job's name on the printer: the same for every attempt of one step and item, and nothing about the document.</summary>
    public static string JobName(Guid executionId, string nodeId, int iteration) =>
        "verso-" + DocumentKeys.Sha256Hex(Encoding.UTF8.GetBytes($"print/{executionId:N}/{nodeId}/{iteration}"))[..32];

    private static string Choice(JsonElement config, string name, IReadOnlyDictionary<string, string> choices, string fallback) =>
        Text(config, name) is var value && choices.ContainsKey(value) ? value : fallback;

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static int Number(JsonElement config, string name, int fallback) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;
}
