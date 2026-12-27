using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Verso.Application.Ingestion;

/// <summary>
/// A cell, range, whole-column or whole-row reference in a formula. Rows and columns are 1-based; a whole-column reference has rows 0, a whole-row one columns 0.
/// </summary>
/// <param name="Sheet">The sheet named before the <c>!</c>, unquoted (two names joined by <c>:</c> for a 3-D reference); null when none is named.</param>
/// <param name="RelativeRow">A row in it has no <c>$</c>, so a copy of the formula on another row would have to point somewhere else.</param>
internal sealed record FormulaReference(string? Sheet, string Text, int FirstColumn, int FirstRow, int LastColumn, int LastRow, bool RelativeRow, bool AbsoluteLastRow)
{
    public bool WholeColumns => FirstRow == 0;

    /// <summary>The same reference ending at another row: <c>$C$6</c> or <c>$C$6:$C$6</c> to 40 is <c>$C$6:$C$40</c>.</summary>
    public string EndingAt(int row)
    {
        if (row == LastRow)
        {
            return Text;
        }

        var parts = Text.Split(':');
        var last = parts[^1];
        var letters = last.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return parts[0] + ":" + letters + row.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>What Verso needs to know about a formula (ADR 0078): its references, the functions it calls and whether it is nothing but references.</summary>
internal sealed record FormulaScan(IReadOnlyList<FormulaReference> References, IReadOnlyList<string> Functions, bool OnlyReferences, bool StartsProgram);

/// <summary>
/// Finds the references and function names in an Excel formula, as they are stored in the file (English names, commas). It skips text in quotes and the column
/// names of structured references (<c>Lines[Amount]</c>). It is a scanner, not a parser: it never calculates anything, and what it doesn't recognise it leaves alone.
/// </summary>
internal static partial class ExcelFormula
{
    private const int MaxRow = 1_048_576;
    private const int MaxColumn = 16_384;

    [GeneratedRegex(@"^(\$?)([A-Za-z]{1,3})(\$?)([0-9]{1,7})$")]
    private static partial Regex CellPattern();

    [GeneratedRegex(@"^\$?([A-Za-z]{1,3})$")]
    private static partial Regex ColumnPattern();

    [GeneratedRegex(@"^(\$?)([0-9]{1,7})$")]
    private static partial Regex RowPattern();

    public static FormulaScan Scan(string formula)
    {
        var references = new List<FormulaReference>();
        var functions = new List<string>();
        var (_, only, program) = Walk(formula, r => { references.Add(r); return r.Text; }, functions);
        return new FormulaScan(references, functions, only && references.Count > 0, program);
    }

    /// <summary>The formula with each reference replaced by what <paramref name="change"/> gives for it (the sheet name before it is kept).</summary>
    public static string Rewrite(string formula, Func<FormulaReference, string> change) => Walk(formula, change, []).Text;

    private static (string Text, bool OnlyReferences, bool StartsProgram) Walk(string formula, Func<FormulaReference, string> change, List<string> functions)
    {
        var result = new StringBuilder(formula.Length);
        var only = true;
        var program = false;
        string? sheet = null;
        var i = 0;
        while (i < formula.Length)
        {
            var c = formula[i];
            if (c == '"')
            {
                var end = QuoteEnd(formula, i, '"');
                result.Append(formula, i, end - i);
                (i, sheet, only) = (end, null, false);
            }
            else if (c == '\'')
            {
                var end = QuoteEnd(formula, i, '\'');
                result.Append(formula, i, end - i);
                if (end < formula.Length && formula[end] == '!')
                {
                    sheet = formula[(i + 1)..(end - 1)].Replace("''", "'", StringComparison.Ordinal);
                    result.Append('!');
                    end++;
                }

                i = end;
            }
            else if (c == '[')
            {
                var end = BracketEnd(formula, i);
                result.Append(formula, i, end - i);
                (i, only) = (end, false);
            }
            else if (IsWord(c))
            {
                var end = WordEnd(formula, i);
                var word = formula[i..end];
                if (end < formula.Length && formula[end] == '!')
                {
                    // Sheet1!A1, or the second half of Sheet1:Sheet3!A1 (its first half was copied as an ordinary word).
                    sheet = i > 0 && formula[i - 1] == ':' ? ":" + word : word;
                    result.Append(word).Append('!');
                    i = end + 1;
                    continue;
                }

                if (end < formula.Length && formula[end] == '(')
                {
                    functions.Add(word);
                    result.Append(word);
                    (i, sheet, only) = (end, null, false);
                    continue;
                }

                if (Reference(formula, word, ref end, sheet) is { } reference)
                {
                    result.Append(change(reference));
                }
                else
                {
                    result.Append(word);
                    only = false;
                }

                (i, sheet) = (end, null);
            }
            else
            {
                // '|' is no Excel operator: outside quotes it only appears in a DDE link such as cmd|'/c calc'!A0.
                program |= c == '|';
                only &= c is ',' or '(' or ')' or ' ';
                result.Append(c);
                i++;
            }
        }

        return (result.ToString(), only, program);
    }

    /// <summary>The reference that starts with <paramref name="word"/>, with the part after a colon when there is one.</summary>
    private static FormulaReference? Reference(string formula, string word, ref int end, string? sheet)
    {
        string? second = null;
        var secondEnd = end;
        if (end + 1 < formula.Length && formula[end] == ':' && IsWord(formula[end + 1]))
        {
            secondEnd = WordEnd(formula, end + 1);
            second = formula[(end + 1)..secondEnd];
            if (secondEnd < formula.Length && formula[secondEnd] is '(' or '!')
            {
                second = null; // A1:INDEX(…) or A1:Sheet2!B1: the first cell stands alone here
            }
        }

        if (Cell(word) is { } first)
        {
            if (second is not null && Cell(second) is { } last)
            {
                end = secondEnd;
                return new FormulaReference(sheet, word + ":" + second, Math.Min(first.Column, last.Column), Math.Min(first.Row, last.Row),
                    Math.Max(first.Column, last.Column), Math.Max(first.Row, last.Row), first.Relative || last.Relative, !last.Relative);
            }

            return new FormulaReference(sheet, word, first.Column, first.Row, first.Column, first.Row, first.Relative, !first.Relative);
        }

        if (second is not null && ColumnPattern().Match(word) is { Success: true } c1 && ColumnPattern().Match(second) is { Success: true } c2)
        {
            end = secondEnd;
            return new FormulaReference(sheet, word + ":" + second, Column(c1.Groups[1].Value), 0, Column(c2.Groups[1].Value), 0, false, false);
        }

        if (second is not null && RowPattern().Match(word) is { Success: true } r1 && RowPattern().Match(second) is { Success: true } r2)
        {
            end = secondEnd;
            var (a, b) = (int.Parse(r1.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(r2.Groups[2].Value, CultureInfo.InvariantCulture));
            return new FormulaReference(sheet, word + ":" + second, 0, Math.Min(a, b), 0, Math.Max(a, b), r1.Groups[1].Length == 0 || r2.Groups[1].Length == 0, r2.Groups[1].Length > 0);
        }

        return null;
    }

    /// <summary>The 1-based column and row of a cell such as <c>$C$6</c>; null when the text isn't one.</summary>
    internal static (int Column, int Row, bool Relative)? Cell(string text)
    {
        var match = CellPattern().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var column = Column(match.Groups[2].Value);
        var row = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
        return column > MaxColumn || row is < 1 or > MaxRow ? null : (column, row, match.Groups[3].Length == 0);
    }

    private static int Column(string letters) => letters.Aggregate(0, (n, ch) => (n * 26) + (char.ToUpperInvariant(ch) - 'A' + 1));

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '$' or '_' or '.' or '\\' or '?';

    private static int WordEnd(string s, int i)
    {
        while (i < s.Length && IsWord(s[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>The position after the closing quote; a doubled quote is part of the text.</summary>
    private static int QuoteEnd(string s, int start, char quote)
    {
        for (var i = start + 1; i < s.Length; i++)
        {
            if (s[i] == quote)
            {
                if (i + 1 < s.Length && s[i + 1] == quote)
                {
                    i++;
                    continue;
                }

                return i + 1;
            }
        }

        return s.Length;
    }

    /// <summary>The position after the bracket that closes this one; an apostrophe takes the next character as it is.</summary>
    private static int BracketEnd(string s, int start)
    {
        var depth = 0;
        for (var i = start; i < s.Length; i++)
        {
            switch (s[i])
            {
                case '\'':
                    i++;
                    break;
                case '[':
                    depth++;
                    break;
                case ']' when --depth == 0:
                    return i + 1;
            }
        }

        return s.Length;
    }
}
