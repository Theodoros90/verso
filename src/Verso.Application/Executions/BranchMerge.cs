using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Executions;

/// <summary>
/// What Wait for branches does with the data of the two paths (ADR 0038). With <see cref="Merge"/> the steps after the join see both paths' data:
/// a three-way merge of the data at the fork (base) with the data each path arrived with. With <see cref="BranchB"/> (every step saved before ADR 0038,
/// which has no <c>data</c> setting) they see Branch B's data only, as ADR 0009 had it.
/// </summary>
public static class BranchMerge
{
    public const string Merge = "merge";
    public const string BranchB = "branch-b";

    /// <summary>The name a path gets when the whole data (not one property of it) is meant.</summary>
    public const string WholeData = "(all data)";

    /// <summary>The most paths a step result or a message lists.</summary>
    public const int MaxListedFromA = 50;
    public const int MaxListedConflicts = 10;

    public static readonly IReadOnlyDictionary<string, string> Modes = new Dictionary<string, string>
    {
        [Merge] = "Both paths' data",
        [BranchB] = "Branch B's data only",
    };

    /// <summary>The join's <c>data</c> setting. Missing or unknown: <see cref="BranchB"/>, so a version published before ADR 0038 behaves as it did.</summary>
    public static string Mode(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() == Merge ? Merge : BranchB;

    /// <summary>The merged data (null when there is a conflict), the paths whose value came from Branch A, and the conflicting paths. Paths never carry values.</summary>
    public sealed record Result(JsonElement? Data, IReadOnlyList<string> FromA, IReadOnlyList<string> Conflicts);

    /// <summary>
    /// Three-way merge. For every property: unchanged by A → B's value; unchanged by B → A's value; changed alike by both → that value; changed by both and all
    /// three objects (a missing base counts as empty) → merged property by property; otherwise a conflict. A removed property is a change. Lists and scalars
    /// are compared and taken whole (JSON equality, lists in order).
    /// </summary>
    public static Result Run(JsonElement @base, JsonElement a, JsonElement b)
    {
        var fromA = new List<string>();
        var conflicts = new List<string>();
        var (present, merged) = Value(@base, a, b, "", fromA, conflicts);
        return conflicts.Count > 0 || !present
            ? new Result(null, fromA, conflicts)
            : new Result(merged is null ? JsonSerializer.SerializeToElement<object?>(null) : JsonSerializer.SerializeToElement(merged), fromA, conflicts);
    }

    // A missing value is default(JsonElement) (ValueKind Undefined), which is not the same as JSON null. Present false: the property is left out.
    private static (bool Present, JsonNode? Node) Value(JsonElement @base, JsonElement a, JsonElement b, string path, List<string> fromA, List<string> conflicts)
    {
        if (Same(a, @base))
        {
            return Copy(b);
        }

        if (Same(b, @base))
        {
            fromA.Add(path.Length == 0 ? WholeData : path);
            return Copy(a);
        }

        if (Same(a, b))
        {
            return Copy(a);
        }

        if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object && @base.ValueKind is JsonValueKind.Object or JsonValueKind.Undefined)
        {
            var result = new JsonObject();
            foreach (var name in Names(b).Concat(Names(a)).Concat(Names(@base)).Distinct(StringComparer.Ordinal))
            {
                var (present, node) = Value(Property(@base, name), Property(a, name), Property(b, name), path.Length == 0 ? name : path + "." + name, fromA, conflicts);
                if (present)
                {
                    result[name] = node;
                }
            }

            return (true, result);
        }

        conflicts.Add(path.Length == 0 ? WholeData : path);
        return (false, null);
    }

    private static (bool Present, JsonNode? Node) Copy(JsonElement e) =>
        e.ValueKind == JsonValueKind.Undefined ? (false, null) : (true, JsonNode.Parse(e.GetRawText()));

    private static bool Same(JsonElement x, JsonElement y) =>
        x.ValueKind == JsonValueKind.Undefined || y.ValueKind == JsonValueKind.Undefined
            ? x.ValueKind == y.ValueKind
            : JsonElement.DeepEquals(x, y);

    private static IEnumerable<string> Names(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object ? e.EnumerateObject().Select(p => p.Name) : [];

    private static JsonElement Property(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
}
