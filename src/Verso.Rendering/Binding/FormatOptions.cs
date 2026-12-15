using System.Globalization;
using System.Text.Json;

namespace Verso.Rendering.Binding;

/// <summary>
/// How the <c>date</c>, <c>time</c>, <c>datetime</c>, <c>money</c> and <c>number</c> filters write values (ADR 0049). An administrator sets
/// them once; each template and workflow version keeps a copy from the moment it was published. <see cref="Default"/> is the output Verso
/// always had (English, EUR), used for every version published before the setting existed. Patterns are checked by <see cref="Validate"/>
/// against a short list of tokens and literals, then given to .NET with the invariant culture, so the server's culture never matters.
/// </summary>
public sealed record FormatOptions(
    string DatePattern,
    string TimePattern,
    string DateTimePattern,
    string DecimalSeparator,
    string ThousandsSeparator,
    string CurrencySymbol,
    string CurrencyPosition,
    bool CurrencySpaced)
{
    public const string Before = "before";
    public const string After = "after";
    public const int MaxPatternLength = 40;
    public const int MaxSymbolLength = 5;

    public static FormatOptions Default { get; } = new("dd MMM yyyy", "HH:mm", "dd MMM yyyy HH:mm", ".", ",", "€", Before, false);

    private static readonly string[] DateTokens = ["dd", "MM", "MMM", "MMMM", "yy", "yyyy"];
    private static readonly string[] TimeTokens = ["HH", "hh", "mm", "ss", "tt"];
    private static readonly string[] DecimalSeparators = [".", ","];
    private static readonly string[] ThousandsSeparators = [",", ".", " ", "'", ""];
    private const string Literals = "/-.:, ";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Field errors keyed by camelCase property name, or null when every value is usable.</summary>
    public static IReadOnlyDictionary<string, string[]>? Validate(FormatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new Dictionary<string, string[]>();
        CheckPattern("datePattern", options.DatePattern, DateTokens, errors);
        CheckPattern("timePattern", options.TimePattern, TimeTokens, errors);
        CheckPattern("dateTimePattern", options.DateTimePattern, [.. DateTokens, .. TimeTokens], errors);

        if (!DecimalSeparators.Contains(options.DecimalSeparator ?? "\0"))
        {
            errors["decimalSeparator"] = ["Use a point (.) or a comma (,)."];
        }

        if (!ThousandsSeparators.Contains(options.ThousandsSeparator ?? "\0"))
        {
            errors["thousandsSeparator"] = ["Use a comma, a point, a space, an apostrophe or nothing."];
        }
        else if (options.ThousandsSeparator == options.DecimalSeparator)
        {
            errors["thousandsSeparator"] = ["Must differ from the decimal separator."];
        }

        var symbol = options.CurrencySymbol ?? "";
        if (symbol.Trim().Length == 0 || symbol.Length > MaxSymbolLength || symbol.Any(c => char.IsControl(c) || c is '<' or '>' or '&' or '"' or '{' or '}'))
        {
            errors["currencySymbol"] = [$"1–{MaxSymbolLength} characters, such as €, EUR or $."];
        }

        if (options.CurrencyPosition is not (Before or After))
        {
            errors["currencyPosition"] = [$"Use '{Before}' or '{After}'."];
        }

        return errors.Count == 0 ? null : errors;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The options stored as <paramref name="json"/>, or null when there are none or they are unusable.</summary>
    public static FormatOptions? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var options = JsonSerializer.Deserialize<FormatOptions>(json, Json);
            return options is not null && Validate(options) is null ? options : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A version's frozen options; <see cref="Default"/> for versions published before ADR 0049 (or an unusable value).</summary>
    public static FormatOptions OrDefault(string? json) => FromJson(json) ?? Default;

    internal string Number(decimal value) => Separators(value.ToString("#,##0.##########", CultureInfo.InvariantCulture));

    internal string Money(decimal value)
    {
        var rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        var amount = Separators(Math.Abs(rounded).ToString("#,##0.00", CultureInfo.InvariantCulture));
        var space = CurrencySpaced ? " " : "";
        var text = CurrencyPosition == After ? amount + space + CurrencySymbol : CurrencySymbol + space + amount;
        return (rounded < 0 ? "-" : "") + text;
    }

    private string Separators(string invariant) =>
        string.Concat(invariant.Select(c => c switch { ',' => ThousandsSeparator, '.' => DecimalSeparator, _ => c.ToString() }));

    private static void CheckPattern(string field, string? pattern, string[] tokens, Dictionary<string, string[]> errors)
    {
        var problem = PatternProblem(pattern ?? "", tokens);
        if (problem is not null)
        {
            errors[field] = [problem];
        }
    }

    private static string? PatternProblem(string pattern, string[] tokens)
    {
        if (pattern.Length == 0 || pattern.Length > MaxPatternLength)
        {
            return $"1–{MaxPatternLength} characters.";
        }

        var hasToken = false;
        for (var i = 0; i < pattern.Length;)
        {
            var c = pattern[i];
            if (char.IsAsciiLetter(c))
            {
                var end = i;
                while (end < pattern.Length && pattern[end] == c)
                {
                    end++;
                }

                var token = pattern[i..end];
                if (!tokens.Contains(token, StringComparer.Ordinal))
                {
                    return $"'{token}' can't be used here. Use: {string.Join(" ", tokens)}.";
                }

                hasToken = true;
                i = end;
            }
            else if (Literals.Contains(c))
            {
                i++;
            }
            else
            {
                return $"'{c}' can't be used. Between the parts use / - . : , or a space.";
            }
        }

        return hasToken ? null : "Needs at least one part, such as dd or HH.";
    }
}
