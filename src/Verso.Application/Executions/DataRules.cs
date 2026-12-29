using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>A problem found in the run's data by Check data with AI (ADR 0091). <paramref name="Source"/>: <c>rule</c> (Verso, exact) or <c>model</c> (a suggestion).</summary>
/// <param name="Field">Where: a data path, list items from 0 (<c>lines[2].amount</c>), the form Human review names its cells in.</param>
/// <param name="OtherField">The field it conflicts with, if any.</param>
/// <param name="FieldKnown">False when the model named a field the checked data doesn't have. Such a finding is kept and marked.</param>
public sealed record DataFinding(string Field, string? OtherField, string Kind, string Source, string Explanation, bool FieldKnown = true);

/// <summary>One line of the step's exact rules: a check of one field, or a comparison of a field with a field, a sum of fields or the sum of a list's field.</summary>
public sealed record DataRule(int Line, string Text, string Field, string Check, IReadOnlyList<DataRuleTerm> Right, decimal? Within = null);

/// <summary>One term of a comparison's right side. <paramref name="List"/>: the list whose <paramref name="Path"/> field is added up.</summary>
public sealed record DataRuleTerm(string Path, bool Minus = false, string? List = null);

/// <summary>
/// The exact rules of Check data with AI (ADR 0091), checked by Verso and never by the model: <c>required invoice.number</c>, <c>iban payment.iban</c>,
/// <c>invoice.dueDate &gt;= invoice.date</c>, <c>totals.net = sum lines.amount within 0.01</c>. Required and types are those of Validate data
/// (<see cref="ValidationRules"/>). A comparison that can't be made is a finding too. Findings name fields and rules, never a value.
/// </summary>
public static partial class DataRules
{
    public const int MaxRules = 30;
    public const int MaxLength = 4000;
    public const string Required = "required";

    public const string Missing = "missing";
    public const string Invalid = "invalid";
    public const string Inconsistent = "inconsistent";
    public const string Rule = "rule";

    /// <summary>More digits than this don't fit a decimal exactly.</summary>
    private const int MaxDigits = 28;

    [GeneratedRegex(@"^(?<left>[^\s<>=]+)\s*(?<op><=|>=|=|<|>)\s*(?<right>.+?)(\s+within\s+(?<within>\S+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Comparison();

    [GeneratedRegex("^[0-9]{1,12}([.][0-9]{1,8})?$", RegexOptions.CultureInvariant)]
    private static partial Regex Tolerance();

    /// <summary>The rules, one per line; empty lines are skipped. The problem names the line, in the author's words.</summary>
    public static (IReadOnlyList<DataRule> Rules, string? Problem) Parse(string? text)
    {
        var rules = new List<DataRule>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return (rules, null);
        }

        if (text.Length > MaxLength)
        {
            return (rules, $"The rules are longer than {MaxLength} characters.");
        }

        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (rules.Count == MaxRules)
            {
                return (rules, $"There are more than {MaxRules} rules.");
            }

            var (rule, problem) = ParseLine(number, line);
            if (rule is null)
            {
                return (rules, $"Rule line {number}: {problem}");
            }

            rules.Add(rule);
        }

        return (rules, null);
    }

    private static (DataRule? Rule, string? Problem) ParseLine(int number, string line)
    {
        if (line.IndexOfAny(['=', '<', '>']) < 0)
        {
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return words.Length == 2 && (words[0] == Required || ValidationRules.HasType(words[0])) && DataPath.IsValid(words[1])
                ? (new DataRule(number, line, words[1], words[0], []), null)
                : (null, "write required invoice.number, a type (text, number, date, email, eu-vat or iban) and a field, or a comparison such as totals.gross = totals.net + totals.vat.");
        }

        var match = Comparison().Match(line);
        if (!match.Success || !DataPath.IsValid(match.Groups["left"].Value))
        {
            return (null, "a comparison starts with one field, such as totals.net = sum lines.amount.");
        }

        var check = match.Groups["op"].Value;
        decimal? within = null;
        if (match.Groups["within"].Success)
        {
            if (check is "<" or ">" || !Tolerance().IsMatch(match.Groups["within"].Value))
            {
                return (null, "within takes a number such as 0.01, and works with =, <= and >=.");
            }

            within = decimal.Parse(match.Groups["within"].Value, CultureInfo.InvariantCulture);
        }

        var (terms, problem) = ParseTerms(match.Groups["right"].Value.Trim());
        return problem is null ? (new DataRule(number, line, match.Groups["left"].Value, check, terms, within), null) : (null, problem);
    }

    private static (List<DataRuleTerm> Terms, string? Problem) ParseTerms(string right)
    {
        const string help = "the right side is a field, fields joined by + or -, or sum lines.amount.";
        var words = right.Replace("+", " + ", StringComparison.Ordinal).Replace("-", " - ", StringComparison.Ordinal).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words is ["sum", var summed])
        {
            var dot = summed.LastIndexOf('.');
            return dot > 0 && DataPath.IsValid(summed) ? ([new DataRuleTerm(summed[(dot + 1)..], List: summed[..dot])], null) : ([], "write the list and its field, such as sum lines.amount.");
        }

        var terms = new List<DataRuleTerm>();
        for (var i = 0; i < words.Length; i++)
        {
            if (i % 2 == 1 ? words[i] is not ("+" or "-") : !DataPath.IsValid(words[i]))
            {
                return ([], help);
            }

            if (i % 2 == 0)
            {
                terms.Add(new DataRuleTerm(words[i], Minus: i > 0 && words[i - 1] == "-"));
            }
        }

        return words.Length % 2 == 1 ? (terms, null) : ([], help);
    }

    /// <summary>What the rules find, in their order. Empty: every rule passed.</summary>
    public static List<DataFinding> Check(IReadOnlyList<DataRule> rules, JsonElement data)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return [.. rules.Select(r => CheckOne(r, data)).OfType<DataFinding>()];
    }

    private static DataFinding? CheckOne(DataRule rule, JsonElement data)
    {
        DataFinding Found(string kind, string text, string? field = null, string? other = null) => new(field ?? rule.Field, other, kind, Rule, $"{text} (rule line {rule.Line})");

        if (rule.Check == Required)
        {
            return ValidationRules.IsMissing(data, rule.Field) ? Found(Missing, "Missing or empty") : null;
        }

        if (rule.Right.Count == 0)
        {
            // As in Validate data: a missing value passes a type check.
            return DataPath.TryResolve(data, rule.Field, out var typed) && ValidationRules.CheckType(rule.Check, typed) is { } expected ? Found(Invalid, $"Wrong format: {expected}") : null;
        }

        DataFinding? Unusable(string path, string? problem) =>
            problem is null ? null : Found(problem == NoValue ? Missing : Invalid, $"Can't check '{rule.Text}': {problem}", path);

        var (left, leftProblem) = Read(data, rule.Field);
        if (Unusable(rule.Field, leftProblem) is { } badLeft)
        {
            return badLeft;
        }

        var other = rule.Right is [{ List: null } only] ? only.Path : null;
        object right;
        try
        {
            if (rule.Right is [{ List: { } list } term])
            {
                var (sum, where, problem) = Sum(data, list, term.Path);
                if (Unusable(where, problem) is { } badSum)
                {
                    return badSum;
                }

                right = sum;
            }
            else
            {
                var values = new List<object>();
                foreach (var t in rule.Right)
                {
                    var (value, problem) = Read(data, t.Path);
                    problem ??= rule.Right.Count > 1 && value is not decimal ? "only numbers can be added up" : null;
                    if (Unusable(t.Path, problem) is { } badTerm)
                    {
                        return badTerm;
                    }

                    values.Add(value!);
                }

                right = values.Count == 1 ? values[0] : rule.Right.Select((t, i) => t.Minus ? -(decimal)values[i] : (decimal)values[i]).Aggregate(0m, (a, b) => a + b);
            }

            if (left!.GetType() != right.GetType() || (left is string && rule.Check != "=") || (left is not decimal && rule.Within is not null))
            {
                return Found(Invalid, $"Can't check '{rule.Text}': the values are not of the same kind, or can't be compared this way", other: other);
            }

            return Holds(rule, left, right) ? null : Found(Inconsistent, $"Does not hold: {rule.Text}", other: other);
        }
        catch (OverflowException)
        {
            return Found(Invalid, $"Can't check '{rule.Text}': the numbers are too large");
        }
    }

    private static bool Holds(DataRule rule, object left, object right)
    {
        if (left is string text)
        {
            return string.Equals(text, (string)right, StringComparison.Ordinal);
        }

        if (left is decimal number)
        {
            var difference = number - (decimal)right;
            var within = rule.Within ?? 0m;
            return rule.Check switch
            {
                "=" => Math.Abs(difference) <= within,
                "<=" => difference <= within,
                ">=" => difference >= -within,
                "<" => difference < 0,
                _ => difference > 0,
            };
        }

        var order = ((DateOnly)left).CompareTo((DateOnly)right);
        return rule.Check switch { "=" => order == 0, "<=" => order <= 0, ">=" => order >= 0, "<" => order < 0, _ => order > 0 };
    }

    private const string NoValue = "there is no value";

    /// <summary>A number as decimal, <c>yyyy-mm-dd</c> as a date, other text as text; otherwise the problem.</summary>
    private static (object? Value, string? Problem) Read(JsonElement data, string path) =>
        ValidationRules.IsMissing(data, path) || !DataPath.TryResolve(data, path, out var value) ? (null, NoValue) : ReadValue(value);

    private static (object? Value, string? Problem) ReadValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return Exact(value) is { } number ? (number, null) : (null, "the number has too many digits");
            case JsonValueKind.String:
                var text = value.GetString()!.Trim();
                return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? (date, null) : (text, null);
            default:
                return (null, "the value is not a number, a date or text");
        }
    }

    /// <summary>Null when a decimal can't hold the number exactly.</summary>
    private static decimal? Exact(JsonElement value)
    {
        var digits = value.GetRawText().Split('e', 'E')[0].Where(char.IsAsciiDigit).SkipWhile(c => c == '0').Count();
        return digits <= MaxDigits && value.TryGetDecimal(out var number) && (number != 0 || digits == 0) ? number : null;
    }

    private static (decimal Sum, string Where, string? Problem) Sum(JsonElement data, string list, string field)
    {
        if (!DataPath.TryResolve(data, list, out var items))
        {
            return (0, list, NoValue);
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            return (0, list, "it is not a list");
        }

        var sum = 0m;
        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            var where = $"{list}[{index++}].{field}";
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return (0, where, NoValue);
            }

            if (value.ValueKind != JsonValueKind.Number || Exact(value) is not { } number)
            {
                return (0, where, "it is not a number that can be added up");
            }

            sum += number;
        }

        return (sum, list, null);
    }
}
