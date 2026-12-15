using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Executions;

namespace Verso.Scripting;

public static class ScriptingRegistration
{
    /// <summary>Worker only: the Jint engine of the Transform data step's JavaScript rules (ADR 0048). The API never calls this.</summary>
    public static IServiceCollection AddVersoScripting(this IServiceCollection services)
    {
        services.AddSingleton<IScriptRunner, JintScriptRunner>();
        return services;
    }
}

/// <summary>
/// Runs one "Run JavaScript" rule on Jint (ADR 0048). Every run gets a new engine: nothing is shared between rules, runs or workflows. The engine has no
/// .NET access (no CLR interop, no host objects but the data as a JSON string), no eval or new Function, no timers, modules, files or network, and runs
/// in strict mode within <see cref="ScriptLimits"/> (time, memory, recursion, array size). The data goes in as JSON and the result comes out as JSON, so
/// only plain values cross the boundary. Messages name the kind of error and the line; never the error's text, which can hold data values.
/// </summary>
internal sealed class JintScriptRunner : IScriptRunner
{
    /// <summary>The script is the body of a function of <c>data</c>. The prefix is on the script's first line, so the lines Jint reports are the author's.</summary>
    private const string Prefix = "const __verso = function (data) { ";

    private static readonly HashSet<string> ErrorNames = new(StringComparer.Ordinal)
    {
        "Error", "TypeError", "RangeError", "ReferenceError", "SyntaxError", "URIError", "EvalError", "AggregateError",
    };

    /// <summary>The source name of the shared functions (ADR 0051), so an error in them is told apart from one in the rule.</summary>
    private const string LibrarySource = "shared-functions";

    private const string RuleSource = "rule";

    public ScriptOutcome Run(string script, JsonElement data, string? library = null)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            return ScriptOutcome.Fail("transform.script_empty", "the script is empty.");
        }

        if (script.Length > ScriptLimits.MaxLength)
        {
            return ScriptOutcome.Fail("transform.script_too_long", $"the script is longer than {ScriptLimits.MaxLength} characters.");
        }

        if (library is { Length: > ScriptLimits.MaxLibraryLength })
        {
            return ScriptOutcome.Fail("transform.script_library_too_long", $"the shared functions are longer than {ScriptLimits.MaxLibraryLength} characters.");
        }

        using var deadline = new CancellationTokenSource(ScriptLimits.Timeout); // the whole rule; TimeoutInterval below is per call
        var engine = new Engine(options =>
        {
            options.Strict();
            options.TimeoutInterval(ScriptLimits.Timeout);
            options.CancellationToken(deadline.Token);
            options.LimitMemory(ScriptLimits.MaxMemoryBytes);
            options.LimitRecursion(ScriptLimits.MaxRecursion);
            options.MaxArraySize(ScriptLimits.MaxArraySize);
            options.DisableStringCompilation(); // no eval, no new Function
            options.Culture(CultureInfo.InvariantCulture);
            options.LocalTimeZone(TimeZoneInfo.Utc);
        });

        var source = RuleSource;
        try
        {
            engine.SetValue("__input", data.GetRawText());
            if (!string.IsNullOrWhiteSpace(library))
            {
                // ADR 0051: the shared functions run first in this rule's own engine, so their declarations are globals the rule can call. Same limits.
                source = LibrarySource;
                engine.Execute(library, LibrarySource);
                source = RuleSource;
            }

            engine.Execute(Prefix + script + "\n};", RuleSource);
            var result = engine.Evaluate("JSON.stringify(__verso(JSON.parse(__input)))");
            if (!result.IsString())
            {
                return ScriptOutcome.Fail("transform.script_no_value", "the script returned no value (end it with return and the value to write).");
            }

            var json = result.AsString();
            return json.Length > ScriptLimits.MaxResultChars
                ? ScriptOutcome.Fail("transform.script_result_too_large", $"the value the script returned is larger than {ScriptLimits.MaxResultChars / 1024} KB.")
                : ScriptOutcome.Ok(JsonNode.Parse(json));
        }
        catch (JavaScriptException ex)
        {
            var name = ex.Error is ObjectInstance error && error.Get("name") is { } n && n.IsString() && ErrorNames.Contains(n.AsString()) ? n.AsString() : null;
            var line = ex.Location.Start.Line;
            if (name == "SyntaxError" && source == LibrarySource)
            {
                return ScriptOutcome.Fail("transform.script_library_syntax", $"the shared functions have a syntax error{(line > 0 ? $" at line {line}" : "")}.");
            }

            var where = line <= 0 ? "" : ex.Location.SourceFile == LibrarySource ? $" at line {line} of the shared functions" : $" at line {line}";
            return ScriptOutcome.Fail(
                name == "SyntaxError" ? "transform.script_syntax" : "transform.script_error",
                name is null ? $"the script threw an error{where}." : $"the script stopped with {(name[0] is 'E' or 'A' or 'U' ? "an" : "a")} {name}{where}.");
        }
        catch (Acornima.ParseErrorException ex)
        {
            return source == LibrarySource
                ? ScriptOutcome.Fail("transform.script_library_syntax", $"the shared functions have a syntax error at line {ex.LineNumber}.")
                : ScriptOutcome.Fail("transform.script_syntax", $"the script has a syntax error at line {ex.LineNumber}.");
        }
        catch (Exception ex) when (ex is TimeoutException or ExecutionCanceledException)
        {
            return ScriptOutcome.Fail("transform.script_timeout", $"the script ran longer than {ScriptLimits.Timeout.TotalSeconds:0} seconds.");
        }
        catch (MemoryLimitExceededException)
        {
            return ScriptOutcome.Fail("transform.script_memory", $"the script used more than {ScriptLimits.MaxMemoryBytes / (1024 * 1024)} MB of memory.");
        }
        catch (RecursionDepthOverflowException)
        {
            return ScriptOutcome.Fail("transform.script_recursion", $"the script's calls nest deeper than {ScriptLimits.MaxRecursion}.");
        }
        catch (JintException)
        {
            return ScriptOutcome.Fail("transform.script_error", "the script stopped with an error.");
        }
    }
}
