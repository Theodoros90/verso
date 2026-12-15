using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Executions;

/// <summary>
/// Runs the JavaScript of a Transform data "Run JavaScript" rule (ADR 0048). Implemented by <c>Verso.Scripting</c> (Jint), registered by the Worker only:
/// the API never runs a script. The script sees a copy of the run data as <c>data</c> and returns the value to write; it has no access to .NET, files,
/// the network, timers or other runs, and runs within <see cref="ScriptLimits"/>.
/// </summary>
public interface IScriptRunner
{
    /// <param name="library">
    /// The shared JavaScript functions (ADR 0051) to run before the rule, in the same engine, so the rule can call them; null or empty for none.
    /// A published version's frozen copy, or the current one for a test run.
    /// </param>
    ScriptOutcome Run(string script, JsonElement data, string? library = null);
}

/// <summary>The value the script returned (JSON), or why it gave none. <see cref="Message"/> never holds a data value or the script's own error text.</summary>
public sealed record ScriptOutcome(JsonNode? Value, string? Code, string? Message)
{
    public bool Failed => Code is not null;

    public static ScriptOutcome Ok(JsonNode? value) => new(value, null, null);

    public static ScriptOutcome Fail(string code, string message) => new(null, code, message);
}

/// <summary>The limits of one script run (ADR 0048). A rule over a limit fails like any rule that can't be applied.</summary>
public static class ScriptLimits
{
    /// <summary>The longest script a rule may hold, in characters.</summary>
    public const int MaxLength = 10_000;

    /// <summary>The longest shared JavaScript functions library (ADR 0051), in characters.</summary>
    public const int MaxLibraryLength = 50_000;

    /// <summary>Wall-clock time per rule.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    /// <summary>Memory the script may allocate.</summary>
    public const long MaxMemoryBytes = 32L * 1024 * 1024;

    /// <summary>How deep calls may nest.</summary>
    public const int MaxRecursion = 100;

    /// <summary>The largest array the script may build.</summary>
    public const uint MaxArraySize = 100_000;

    /// <summary>The largest returned value, as JSON characters.</summary>
    public const int MaxResultChars = 256 * 1024;
}
