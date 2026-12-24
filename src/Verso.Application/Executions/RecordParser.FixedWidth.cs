using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Verso.Application.Executions;

/// <summary>
/// Fixed-width files (ADR 0069): every field sits at fixed character positions, given by the author's layout. Optionally the file has
/// record types (header, detail, trailer…) told apart by a code at fixed positions, and control totals checked against a list.
/// Positions count characters after decoding. One value its type can't read fails the whole file; messages never hold a value.
/// </summary>
public static partial class RecordParser
{
    public const string Fixed = "fixed";
    public const int MaxLayoutLength = 20_000;
    public const int MaxChecksLength = 4_000;
    public const int MaxPosition = 4_000;
    public const int MaxSections = 10;
    public const int MaxFieldsPerSection = 100;
    public const int MaxChecks = 20;

    /// <summary>The date patterns a <c>date</c> field may name. Two-digit years mean 2000–2069 or 1970–1999.</summary>
    public static readonly IReadOnlyList<string> DatePatterns = ["yyyyMMdd", "ddMMyyyy", "MMddyyyy", "yyMMdd", "ddMMyy", "yyyy-MM-dd", "dd/MM/yyyy", "dd.MM.yyyy"];

    private static readonly CultureInfo DateCulture = TwoDigitYearCulture();

    private enum FieldKind
    {
        Text,
        Number,
        Zoned,
        Date,
    }

    private sealed record FixedField(string Name, int Start, int End, FieldKind Kind, int Decimals, string? DatePattern, bool Keep, int Line);

    private sealed record FixedSection(string? Code, string Name, bool IsList, List<FixedField> Fields);

    private sealed record FixedCheck(int Line, string Target, string TargetField, bool Sum, string List, string? ListField, string? WhereField, string? WhereValue);

    private sealed record FixedLayout(List<FixedSection> Sections, bool HasTypes, int TypeStart, int TypeEnd, int? RecordLength, List<FixedCheck> Checks);

    /// <summary>A layout problem: the setting it is in and a message that names the layout line. Null field = the whole step.</summary>
    public sealed record LayoutProblem(string Field, string Message);

    /// <summary>Design-time check of a Fixed-width Parse step: the layout, record type position, record length and checks. Empty when fine.</summary>
    public static IReadOnlyList<LayoutProblem> CheckFixedLayout(JsonElement config)
    {
        var (_, problem) = ReadLayout(config);
        return problem is null ? [] : [problem];
    }

    private static (FixedLayout? Layout, LayoutProblem? Problem) ReadLayout(JsonElement config)
    {
        static (FixedLayout?, LayoutProblem?) Problem(string field, string message) => (null, new LayoutProblem(field, message));

        var text = config.TryGetProperty("layout", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "";
        if (text.Length > MaxLayoutLength)
        {
            return Problem("layout", $"The layout is longer than {MaxLayoutLength:N0} characters.");
        }

        int? recordLength = null;
        var lengthText = RawSetting(config, "recordLength");
        if (lengthText.Length > 0)
        {
            if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length < 1 || length > MaxPosition)
            {
                return Problem("recordLength", $"The record length must be a whole number from 1 to {MaxPosition:N0}, or empty when every record is a line.");
            }

            recordLength = length;
        }

        var typeAt = RawSetting(config, "recordTypeAt");
        int typeStart = 0, typeEnd = 0;
        if (typeAt.Length > 0 && !TryRange(typeAt, out typeStart, out typeEnd))
        {
            return Problem("recordTypeAt", $"The record type position must be like 1 or 1-2: positions from 1 to {MaxPosition:N0}, the first not after the last.");
        }

        var sections = new List<FixedSection>();
        FixedSection? current = null;
        var lineNumber = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('['))
            {
                var heading = SectionHeading().Match(line);
                if (!heading.Success)
                {
                    return Problem("layout", $"Layout line {lineNumber}: a section heading is written [code = name] for one record, or [code = name[]] for a list.");
                }

                if (sections.Count > 0 && sections[0].Code is null)
                {
                    return Problem("layout", $"Layout line {lineNumber}: fields come before the first section heading. With sections, every field belongs to one.");
                }

                var code = heading.Groups["code"].Value.Trim();
                var name = heading.Groups["name"].Value;
                if (sections.Any(s => s.Code == code))
                {
                    return Problem("layout", $"Layout line {lineNumber}: the record code '{code}' has a section already.");
                }

                if (sections.Any(s => s.Name == name))
                {
                    return Problem("layout", $"Layout line {lineNumber}: the name '{name}' is used by another section.");
                }

                if (sections.Count == MaxSections)
                {
                    return Problem("layout", $"The layout has more than {MaxSections} sections.");
                }

                current = new FixedSection(code, name, heading.Groups["list"].Success, []);
                sections.Add(current);
                continue;
            }

            if (current is null)
            {
                current = new FixedSection(null, "", true, []);
                sections.Add(current);
            }

            var (field, fieldProblem) = ReadField(line, lineNumber);
            if (fieldProblem is not null)
            {
                return Problem("layout", fieldProblem);
            }

            if (current.Fields.Any(f => f.Name == field!.Name))
            {
                return Problem("layout", $"Layout line {lineNumber}: the field '{field!.Name}' is named twice{(current.Code is null ? "" : $" in section '{current.Name}'")}.");
            }

            if (current.Fields.Count == MaxFieldsPerSection)
            {
                return Problem("layout", $"Layout line {lineNumber}: a {(current.Code is null ? "layout" : "section")} has at most {MaxFieldsPerSection} fields.");
            }

            if (recordLength is { } max && field!.End > max)
            {
                return Problem("layout", $"Layout line {lineNumber}: the field '{field.Name}' ends at position {field.End}, past the record length {max}.");
            }

            current.Fields.Add(field!);
        }

        if (sections.Count == 0)
        {
            return Problem("layout", "Type the layout: one field per line, such as account = 1-14 or amount = 15-27 | number 2.");
        }

        var hasTypes = sections[0].Code is not null;
        if (sections.FirstOrDefault(s => s.Fields.Count == 0) is { } empty)
        {
            return Problem("layout", $"The section '{empty.Name}' has no fields.");
        }

        if (hasTypes)
        {
            if (typeAt.Length == 0)
            {
                return Problem("recordTypeAt", "The layout has sections: give the position of the record code, such as 1 or 1-2.");
            }

            if (sections.FirstOrDefault(s => s.Code!.Length != typeEnd - typeStart + 1) is { } wrong)
            {
                return Problem("layout", $"The record code '{wrong.Code}' of section '{wrong.Name}' isn't {typeEnd - typeStart + 1} character{(typeEnd == typeStart ? "" : "s")} long, as the record type position says.");
            }

            if (recordLength is { } max && typeEnd > max)
            {
                return Problem("recordTypeAt", $"The record code ends past the record length {max}.");
            }

            if (Setting(config, "records", OneRecord) == AllRecords)
            {
                return Problem("records", "With sections the result is one record holding each section; choose One record and loop over a list section.");
            }
        }
        else if (typeAt.Length > 0)
        {
            return Problem("recordTypeAt", "A record type position needs sections in the layout ([code = name]); leave it empty otherwise.");
        }

        var checksText = config.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
        var (checks, checkProblem) = ReadChecks(checksText, sections, hasTypes);
        return checkProblem is null ? (new FixedLayout(sections, hasTypes, typeStart, typeEnd, recordLength, checks!), null) : Problem("checks", checkProblem);
    }

    private static string RawSetting(JsonElement config, string name) =>
        config.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!.Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        } : "";

    private static bool TryRange(string text, out int start, out int end)
    {
        start = end = 0;
        var parts = text.Split('-');
        if (parts.Length > 2
            || !int.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out start)
            || !int.TryParse(parts[^1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out end))
        {
            return false;
        }

        return start >= 1 && end >= start && end <= MaxPosition;
    }

    private static (FixedField? Field, string? Problem) ReadField(string line, int lineNumber)
    {
        var equals = line.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            return (null, $"Layout line {lineNumber}: a field is written name = start-end | type, such as amount = 15-27 | number 2.");
        }

        var name = line[..equals].Trim();
        if (!Regex.IsMatch(name, ListFieldPattern))
        {
            return (null, $"Layout line {lineNumber}: a field name is letters, digits and '_', not starting with a digit.");
        }

        var rest = line[(equals + 1)..];
        var bar = rest.IndexOf('|', StringComparison.Ordinal);
        var range = (bar < 0 ? rest : rest[..bar]).Trim();
        var typeText = bar < 0 ? "text" : rest[(bar + 1)..].Trim();
        if (!TryRange(range, out var start, out var end))
        {
            return (null, $"Layout line {lineNumber}: the positions of '{name}' must be like 15-27 or 15: from 1 to {MaxPosition:N0}, the first not after the last.");
        }

        var words = typeText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kind = words.Length == 0 ? "text" : words[0].ToLowerInvariant();
        var argument = words.Length > 1 ? words[1] : null;
        if (words.Length > 2)
        {
            return (null, $"Layout line {lineNumber}: '{typeText}' isn't a type. Use text, text keep, number, number 2, zoned, zoned 2 or date yyyyMMdd.");
        }

        switch (kind)
        {
            case "text" when argument is null:
                return (new FixedField(name, start, end, FieldKind.Text, 0, null, false, lineNumber), null);
            case "text" when argument == "keep":
                return (new FixedField(name, start, end, FieldKind.Text, 0, null, true, lineNumber), null);
            case "number" or "zoned":
                var decimals = 0;
                if (argument is not null && (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out decimals) || decimals > 9))
                {
                    return (null, $"Layout line {lineNumber}: the implied decimals of '{name}' must be a number from 0 to 9.");
                }

                return (new FixedField(name, start, end, kind == "number" ? FieldKind.Number : FieldKind.Zoned, decimals, null, false, lineNumber), null);
            case "date":
                var pattern = DatePatterns.FirstOrDefault(p => p == argument);
                if (pattern is null)
                {
                    return (null, $"Layout line {lineNumber}: the date pattern of '{name}' must be one of {string.Join(", ", DatePatterns)}.");
                }

                if (end - start + 1 < pattern.Length)
                {
                    return (null, $"Layout line {lineNumber}: '{name}' is narrower than its date pattern {pattern}.");
                }

                return (new FixedField(name, start, end, FieldKind.Date, 0, pattern, false, lineNumber), null);
            default:
                return (null, $"Layout line {lineNumber}: '{typeText}' isn't a type. Use text, text keep, number, number 2, zoned, zoned 2 or date yyyyMMdd.");
        }
    }

    private static (List<FixedCheck>? Checks, string? Problem) ReadChecks(string text, List<FixedSection> sections, bool hasTypes)
    {
        var checks = new List<FixedCheck>();
        if (text.Length > MaxChecksLength)
        {
            return (null, $"The checks are longer than {MaxChecksLength:N0} characters.");
        }

        var lineNumber = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (!hasTypes)
            {
                return (null, "Checks compare a single-record section (such as a trailer) with a list section, so they need sections in the layout.");
            }

            if (checks.Count == MaxChecks)
            {
                return (null, $"There are more than {MaxChecks} checks.");
            }

            var m = CheckLine().Match(line);
            if (!m.Success)
            {
                return (null, $"Check line {lineNumber}: write trailer.count = count rows, or trailer.total = sum rows.amount, optionally followed by where field = value.");
            }

            var target = sections.FirstOrDefault(s => s.Name == m.Groups["target"].Value);
            if (target is null || target.IsList)
            {
                return (null, $"Check line {lineNumber}: '{m.Groups["target"].Value}' must be a single-record section ([code = name]).");
            }

            var targetField = target.Fields.FirstOrDefault(f => f.Name == m.Groups["targetField"].Value);
            if (targetField is null || targetField.Kind is not (FieldKind.Number or FieldKind.Zoned))
            {
                return (null, $"Check line {lineNumber}: '{m.Groups["target"].Value}.{m.Groups["targetField"].Value}' must be a number or zoned field of that section.");
            }

            var list = sections.FirstOrDefault(s => s.Name == m.Groups["list"].Value);
            if (list is null || !list.IsList)
            {
                return (null, $"Check line {lineNumber}: '{m.Groups["list"].Value}' must be a list section ([code = name[]]).");
            }

            var sum = m.Groups["op"].Value == "sum";
            string? listField = null;
            if (sum)
            {
                var named = m.Groups["listField"].Success ? list.Fields.FirstOrDefault(f => f.Name == m.Groups["listField"].Value) : null;
                if (named is null || named.Kind is not (FieldKind.Number or FieldKind.Zoned))
                {
                    return (null, $"Check line {lineNumber}: sum needs a number or zoned field of '{list.Name}', such as sum {list.Name}.amount.");
                }

                listField = named.Name;
            }
            else if (m.Groups["listField"].Success)
            {
                return (null, $"Check line {lineNumber}: count takes the list only, such as count {list.Name}.");
            }

            string? whereField = null, whereValue = null;
            if (m.Groups["where"].Success)
            {
                var named = list.Fields.FirstOrDefault(f => f.Name == m.Groups["where"].Value);
                if (named is null || named.Kind != FieldKind.Text)
                {
                    return (null, $"Check line {lineNumber}: where needs a text field of '{list.Name}'.");
                }

                whereField = named.Name;
                whereValue = m.Groups["value"].Value.Trim();
            }

            checks.Add(new FixedCheck(lineNumber, target.Name, targetField.Name, sum, list.Name, listField, whereField, whereValue));
        }

        return (checks, null);
    }

    // Reading --------------------------------------------------------------------------------------------------------

    /// <summary>The records of a fixed-width file: a list without sections, an object of sections with them.</summary>
    private static JsonNode FromFixed(string text, JsonElement config, out Dictionary<string, int>? sections)
    {
        sections = null;
        var (layout, problem) = ReadLayout(config);
        if (layout is null)
        {
            throw new ParseException("parse.layout", problem!.Message);
        }

        var records = SplitRecords(text, layout.RecordLength);
        if (records.Count == 0)
        {
            throw new ParseException("parse.no_content", "The file has no records.");
        }

        if (!layout.HasTypes)
        {
            var section = layout.Sections[0];
            if (records.Count > MaxCsvRows)
            {
                throw new ParseException("parse.too_large", $"The file has more than {MaxCsvRows:N0} records.");
            }

            var list = new JsonArray();
            foreach (var (number, record) in records)
            {
                list.Add(ReadRecord(record, number, section, layout.RecordLength is not null));
            }

            return list;
        }

        var lists = layout.Sections.Where(s => s.IsList).ToDictionary(s => s.Name, _ => new JsonArray());
        var singles = new Dictionary<string, JsonObject>();
        var counts = layout.Sections.ToDictionary(s => s.Name, _ => 0);
        foreach (var (number, record) in records)
        {
            var code = Slice(record, layout.TypeStart, layout.TypeEnd);
            var section = layout.Sections.FirstOrDefault(s => s.Code == code);
            if (section is null)
            {
                throw new ParseException("parse.unknown_record", $"{Where(number, layout.RecordLength is not null)}: its record code (positions {Positions(layout.TypeStart, layout.TypeEnd)}) matches no section of the layout.");
            }

            counts[section.Name]++;
            if (section.IsList)
            {
                if (counts[section.Name] > MaxCsvRows)
                {
                    throw new ParseException("parse.too_large", $"The file has more than {MaxCsvRows:N0} '{section.Name}' records.");
                }

                lists[section.Name].Add(ReadRecord(record, number, section, layout.RecordLength is not null));
            }
            else if (counts[section.Name] == 1)
            {
                singles[section.Name] = ReadRecord(record, number, section, layout.RecordLength is not null);
            }
        }

        foreach (var section in layout.Sections.Where(s => !s.IsList && counts[s.Name] != 1))
        {
            throw new ParseException("parse.record_count", $"The file must have one '{section.Name}' record (code {section.Code}); it has {counts[section.Name]}.");
        }

        var root = new JsonObject();
        foreach (var section in layout.Sections)
        {
            root[section.Name] = section.IsList ? lists[section.Name] : singles[section.Name];
        }

        foreach (var check in layout.Checks)
        {
            RunCheck(check, root);
        }

        sections = counts;
        return root;
    }

    private static void RunCheck(FixedCheck check, JsonObject root)
    {
        var expected = root[check.Target]![check.TargetField] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : (decimal?)null;
        var items = root[check.List]!.AsArray()
            .Select(i => i!.AsObject())
            .Where(i => check.WhereField is null || (i[check.WhereField] is JsonValue w && w.TryGetValue<string>(out var s) && s == check.WhereValue))
            .ToList();
        decimal actual;
        try
        {
            actual = check.Sum
                ? items.Sum(i => i[check.ListField!] is JsonValue n && n.TryGetValue<decimal>(out var x) ? x : 0m)
                : items.Count;
        }
        catch (OverflowException)
        {
            throw new ParseException("parse.check_failed", $"Check line {check.Line}: the sum of '{check.List}.{check.ListField}' is too large to compare.");
        }

        if (expected != actual)
        {
            var what = check.Sum ? $"The sum of '{check.List}.{check.ListField}'" : $"The count of '{check.List}'";
            var filter = check.WhereField is null ? "" : $" where '{check.WhereField}' is '{check.WhereValue}'";
            throw new ParseException("parse.check_failed", $"Check line {check.Line}: {what}{filter} doesn't match '{check.Target}.{check.TargetField}'.");
        }
    }

    /// <summary>
    /// Records with their 1-based line (or record) numbers. Lines: every line break ends a record, empty lines are skipped and blank
    /// lines at the start and end are dropped. Record length: the text is cut into equal pieces; one trailing line break is tolerated.
    /// </summary>
    private static List<(int Number, string Record)> SplitRecords(string text, int? recordLength)
    {
        text = text.TrimStart('\uFEFF').TrimEnd('\u001A');
        var records = new List<(int, string)>();
        if (recordLength is { } length)
        {
            text = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text.EndsWith('\n') || text.EndsWith('\r') || text.EndsWith('\u0085') ? text[..^1] : text;
            if (text.Length % length != 0)
            {
                throw new ParseException("parse.record_length", $"The file is {text.Length:N0} characters long, which isn't a whole number of {length}-character records.");
            }

            for (var i = 0; i < text.Length / length; i++)
            {
                records.Add((i + 1, text.Substring(i * length, length)));
            }

            return records;
        }

        var lines = LineBreak().Split(text);
        var first = 0;
        var last = lines.Length - 1;
        while (first <= last && string.IsNullOrWhiteSpace(lines[first]))
        {
            first++;
        }

        while (last >= first && string.IsNullOrWhiteSpace(lines[last]))
        {
            last--;
        }

        for (var i = first; i <= last; i++)
        {
            if (lines[i].Length > 0)
            {
                records.Add((i + 1, lines[i]));
            }
        }

        return records;
    }

    private static JsonObject ReadRecord(string record, int number, FixedSection section, bool byLength)
    {
        var result = new JsonObject();
        foreach (var field in section.Fields)
        {
            var raw = Slice(record, field.Start, field.End);
            result[field.Name] = field.Kind switch
            {
                FieldKind.Text => JsonValue.Create(field.Keep ? raw : raw.Trim()),
                FieldKind.Number => ReadNumber(raw, field, number, byLength),
                FieldKind.Zoned => ReadZoned(raw, field, number, byLength),
                _ => ReadDate(raw, field, number, byLength),
            };
        }

        return result;
    }

    /// <summary>The characters at positions start..end; a record that ends earlier reads as if padded with spaces.</summary>
    private static string Slice(string record, int start, int end)
    {
        var width = end - start + 1;
        if (start > record.Length)
        {
            return new string(' ', width);
        }

        var piece = record.Substring(start - 1, Math.Min(width, record.Length - start + 1));
        return piece.Length == width ? piece : piece.PadRight(width);
    }

    private static string Where(int number, bool byLength) => byLength ? $"Record {number}" : $"Line {number}";

    private static string Positions(int start, int end) => start == end ? $"{start}" : $"{start}–{end}";

    private static ParseException BadValue(FixedField field, int number, bool byLength, string what) =>
        new("parse.fixed_value", $"{Where(number, byLength)}, field '{field.Name}' (positions {Positions(field.Start, field.End)}) {what}.");

    private static JsonValue? ReadNumber(string raw, FixedField field, int number, bool byLength)
    {
        var s = raw.Trim();
        if (s.Length == 0)
        {
            return null;
        }

        var negative = false;
        if (s[0] is '+' or '-')
        {
            negative = s[0] == '-';
            s = s[1..].TrimStart();
        }
        else if (s[^1] is '+' or '-')
        {
            negative = s[^1] == '-';
            s = s[..^1].TrimEnd();
        }

        if (!PlainDigits().IsMatch(s) || (field.Decimals > 0 && s.Contains('.', StringComparison.Ordinal)))
        {
            throw BadValue(field, number, byLength, field.Decimals > 0 ? "isn't a number of digits (its decimals are implied)" : "isn't a number");
        }

        return Number(s, negative, field, number, byLength);
    }

    /// <summary>COBOL signed zoned decimal: the last character carries the sign ({, A–I: +0..+9; }, J–R: −0..−9; a digit: positive).</summary>
    private static JsonValue? ReadZoned(string raw, FixedField field, int number, bool byLength)
    {
        var s = raw.Trim();
        if (s.Length == 0)
        {
            return null;
        }

        var last = s[^1];
        var (digit, negative) = last switch
        {
            >= '0' and <= '9' => (last, false),
            '{' => ('0', false),
            >= 'A' and <= 'I' => ((char)('1' + (last - 'A')), false),
            '}' => ('0', true),
            >= 'J' and <= 'R' => ((char)('1' + (last - 'J')), true),
            _ => ('\0', false),
        };
        var digits = s[..^1] + digit;
        if (digit == '\0' || !digits.All(char.IsAsciiDigit))
        {
            throw BadValue(field, number, byLength, "isn't a signed zoned number");
        }

        return Number(digits, negative, field, number, byLength);
    }

    private static JsonValue Number(string digits, bool negative, FixedField field, int number, bool byLength)
    {
        if (field.Decimals > 0)
        {
            digits = digits.PadLeft(field.Decimals + 1, '0');
            digits = digits[..^field.Decimals] + "." + digits[^field.Decimals..];
        }

        if (!decimal.TryParse((negative ? "-" : "") + digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            || digits.TrimStart('0').Replace(".", "", StringComparison.Ordinal).Length > 28)
        {
            throw BadValue(field, number, byLength, "has more digits than Verso can keep exactly (28)");
        }

        return JsonValue.Create(value);
    }

    private static JsonValue? ReadDate(string raw, FixedField field, int number, bool byLength)
    {
        var s = raw.Trim();
        if (!s.Any(ch => ch is >= '1' and <= '9'))
        {
            return null; // blank or all zeros: no date
        }

        if (!DateTime.TryParseExact(s, field.DatePattern, DateCulture, DateTimeStyles.None, out var date))
        {
            throw BadValue(field, number, byLength, $"isn't a date written {field.DatePattern}");
        }

        return JsonValue.Create(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static CultureInfo TwoDigitYearCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.Calendar.TwoDigitYearMax = 2069;
        return CultureInfo.ReadOnly(culture);
    }

    [GeneratedRegex(@"^\[(?<code>[^=\]]+)=\s*(?<name>[A-Za-z_][A-Za-z0-9_]{0,63})\s*(?<list>\[\])?\]$")]
    private static partial Regex SectionHeading();

    [GeneratedRegex(@"^(?<target>[A-Za-z_][A-Za-z0-9_]*)\.(?<targetField>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<op>count|sum)\s+(?<list>[A-Za-z_][A-Za-z0-9_]*)(\.(?<listField>[A-Za-z_][A-Za-z0-9_]*))?(\s+where\s+(?<where>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<value>.+))?$")]
    private static partial Regex CheckLine();

    [GeneratedRegex(@"^([0-9]+(\.[0-9]*)?|\.[0-9]+)$")]
    private static partial Regex PlainDigits();

    [GeneratedRegex("\r\n|\n|\r|\u0085")]
    private static partial Regex LineBreak();
}
