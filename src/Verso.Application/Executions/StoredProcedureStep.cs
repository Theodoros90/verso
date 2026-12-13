using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Application.Connections;

namespace Verso.Application.Executions;

/// <summary>
/// The Call stored procedure step (ADR 0039): calls ONE procedure by name, as a stored-procedure command, never as SQL text. The name is one or two parts of
/// letters, digits and <c>_</c> (so the driver needs no quoting and nothing can be added to it); names of other databases or linked servers, the system schemas
/// and <c>sp_</c> / <c>xp_</c> procedures are refused (<c>sp_executesql</c> would run any SQL passed to it). The list is defence in depth: the login's EXECUTE grants
/// are the protection.
/// </summary>
public static partial class StoredProcedureStep
{
    public const string Reads = "reads";
    public const string Changes = "changes";

    public const string Found = "found";
    public const string NotFound = "not-found";
    public const string Done = "done";
    public const string Failed = "failed";

    public const int MaxNameLength = 257; // two parts of up to 128 and the dot

    public static readonly IReadOnlyDictionary<string, string> Effects = new Dictionary<string, string>
    {
        [Reads] = "Only reads data",
        [Changes] = "Changes data",
    };

    /// <summary>The databases the step can call procedures on. PostgreSQL procedures can't return rows (use a set-returning function in Query database); Oracle waits for a live server.</summary>
    public static readonly IReadOnlySet<string> Providers = new HashSet<string>(StringComparer.Ordinal) { DatabaseProviders.SqlServer, DatabaseProviders.MySql };

    private static readonly string[] SystemSchemas = ["sys", "information_schema", "mysql", "performance_schema"];

    /// <summary>The step's effect setting; anything but <see cref="Changes"/> is <see cref="Reads"/> (the schema allows only the two).</summary>
    public static string Effect(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("effect", out var e) && e.ValueKind == JsonValueKind.String && e.GetString() == Changes ? Changes : Reads;

    /// <summary>Whether this step changes data (and so is never retried or repeated, like Write to database).</summary>
    public static bool ChangesData(JsonElement config) => Effect(config) == Changes;

    /// <summary>
    /// The step's outputs, from its effect: a procedure that reads leaves by Found (required), Not found or Failed; one that changes data by Done (required) or
    /// Failed. Changing the effect in the designer drops the connections of outputs that go away.
    /// </summary>
    public static IReadOnlyList<Workflows.PortDto> Ports(JsonElement config) => ChangesData(config)
        ? [new(Done, "Done", true), new(Failed, "Failed", false)]
        : [new(Found, "Found", true), new(NotFound, "Not found", false), new(Failed, "Failed", false)];

    /// <summary>Why the name can't be called: <c>procedure.bad_name</c> or <c>procedure.system_not_allowed</c> with a message; null when it can.</summary>
    public static (string Code, string Message)? CheckName(string? name)
    {
        name = name?.Trim() ?? "";
        var parts = name.Split('.');
        if (name.Length == 0 || parts.Length > 2 || parts.Any(p => !Identifier().IsMatch(p)))
        {
            return ("procedure.bad_name",
                "Write the procedure's name as name or schema.name: letters, digits and _, each part up to 128 characters and not starting with a digit. Another database or a linked server can't be named.");
        }

        if (parts.Length == 2 && SystemSchemas.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
        {
            return ("procedure.system_not_allowed", $"Procedures in the '{parts[0]}' schema are the database's own and can't be called.");
        }

        var procedure = parts[^1];
        if (procedure.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || procedure.StartsWith("xp_", StringComparison.OrdinalIgnoreCase))
        {
            return ("procedure.system_not_allowed",
                "Names starting with sp_ or xp_ are the database's system procedures (sp_executesql runs any SQL it is given) and can't be called. Rename a procedure of your own that starts so.");
        }

        return null;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
