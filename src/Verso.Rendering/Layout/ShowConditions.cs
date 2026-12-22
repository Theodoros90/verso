using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;
using Verso.Rendering.Html;

namespace Verso.Rendering.Layout;

/// <summary>
/// Decides whether an element with a "Show when" appears (ADR 0062). Structured comparison only, no expression language:
/// numbers compare as numbers, ISO dates as dates, anything else as text ignoring case and surrounding spaces. Groups hold when
/// all / any of their rules do, read left to right and stopping once decided. A value a rule can't compare is a warning (never an
/// error) and that rule doesn't hold (except not-equals); messages name paths, never values.
/// </summary>
public static partial class ShowConditions
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}([T ][\d:.]+(Z|[+-]\d{2}:?\d{2})?)?$")]
    private static partial Regex IsoDate();

    /// <summary>Whether <paramref name="condition"/> holds for <paramref name="data"/>. Reports nothing.</summary>
    public static bool Holds(ShowCondition condition, JsonElement data) => Evaluate(condition, data, null, "");

    /// <summary>Whether an element shows; <c>null</c> (no "Show when") always does. Problems are reported against <paramref name="elementId"/>.</summary>
    internal static bool Shows(ShowCondition? condition, string elementId, JsonElement data, RenderContext ctx) =>
        condition is null || Evaluate(condition, data, ctx, elementId);

    private static bool Evaluate(ShowCondition condition, JsonElement data, RenderContext? ctx, string elementId) => condition switch
    {
        ConditionGroup { MatchAll: true } g => g.Rules.All(r => Evaluate(r, data, ctx, elementId)),
        ConditionGroup g => g.Rules.Any(r => Evaluate(r, data, ctx, elementId)),
        ConditionRule r => EvaluateRule(r, data, ctx, elementId),
        _ => false,
    };

    private static bool EvaluateRule(ConditionRule c, JsonElement data, RenderContext? ctx, string elementId)
    {
        var found = DataPath.TryResolve(data, c.Path, out var value);
        switch (c.Op)
        {
            case ConditionOp.Filled:
                return found && !IsBlank(value);
            case ConditionOp.Empty:
                return !found || IsBlank(value);
        }

        // A comparison: a missing or non-scalar value equals nothing, so only "not equals" holds.
        var unreadable = c.Op == ConditionOp.IsNot;
        var outcome = unreadable ? "this rule holds" : "this rule doesn't hold";
        if (ReadScalar(found, value, c.Path, outcome, elementId, ctx) is not { } text)
        {
            return unreadable;
        }

        string expected;
        if (c.OtherPath is { } other)
        {
            var otherFound = DataPath.TryResolve(data, other, out var otherValue);
            if (ReadScalar(otherFound, otherValue, other, outcome, elementId, ctx) is not { } otherText)
            {
                return unreadable;
            }

            expected = otherText;
        }
        else
        {
            expected = c.Value ?? "";
        }

        int? order = TryNumber(text, out var a) && TryNumber(expected, out var b) ? a.CompareTo(b)
            : TryDate(text, out var da) && TryDate(expected, out var db) ? da.CompareTo(db)
            : null;

        switch (c.Op)
        {
            case ConditionOp.Is:
                return order is { } eq ? eq == 0 : string.Equals(text.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
            case ConditionOp.IsNot:
                return order is { } ne ? ne != 0 : !string.Equals(text.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (order is not { } o)
        {
            var against = c.OtherPath is null ? "the rule's value" : $"'{c.OtherPath}'";
            ctx?.Report(IssueSeverity.Warning, "condition.not_comparable", $"'{c.Path}' and {against} aren't both numbers or both dates (yyyy-mm-dd); this rule doesn't hold.", elementId, c.Path);
            return false;
        }

        return c.Op switch
        {
            ConditionOp.Greater => o > 0,
            ConditionOp.GreaterOrEqual => o >= 0,
            ConditionOp.Less => o < 0,
            ConditionOp.LessOrEqual => o <= 0,
            _ => false,
        };
    }

    /// <summary>The value's text, or null (reported) when it is missing or not a single value.</summary>
    private static string? ReadScalar(bool found, JsonElement value, string path, string outcome, string elementId, RenderContext? ctx)
    {
        if (!found)
        {
            ctx?.Report(IssueSeverity.Warning, "condition.missing", $"No value for '{path}'; {outcome}.", elementId, path);
            return null;
        }

        if (!Filters.TryGetScalarText(value, out var text))
        {
            ctx?.Report(IssueSeverity.Warning, "condition.not_scalar", $"'{path}' is a {value.ValueKind.ToString().ToLowerInvariant()}, not a single value; {outcome}.", elementId, path);
            return null;
        }

        return text;
    }

    private static bool IsBlank(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array => value.GetArrayLength() == 0,
        JsonValueKind.Object => !value.EnumerateObject().Any(),
        _ => false, // numbers (0 too) and true / false are filled
    };

    private static bool TryNumber(string s, out decimal value) =>
        decimal.TryParse(s.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value);

    private static bool TryDate(string s, out DateTimeOffset value)
    {
        value = default;
        var t = s.Trim();
        return IsoDate().IsMatch(t)
            && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }
}
