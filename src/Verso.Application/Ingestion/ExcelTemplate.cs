using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Verso.Application.Executions;
using Verso.Rendering.Binding;

namespace Verso.Application.Ingestion;

/// <summary>One sheet of an Excel template, as an administrator sees it after an upload.</summary>
/// <param name="List">The list its repeating row is filled from; null when it has none.</param>
/// <param name="Placeholders">The data paths its cells use, once each; a field of the list as <c>lines[].amount</c>.</param>
public sealed record ExcelTemplateSheet(string Name, bool Hidden, bool HasNotes, string? List, IReadOnlyList<string> Placeholders);

/// <summary>What an upload turned out to be: its sheets, or the reasons it can't be used (each names the sheet and cell).</summary>
public sealed record ExcelTemplateCheck(IReadOnlyList<ExcelTemplateSheet> Sheets, IReadOnlyList<string> Problems);

public sealed record ExcelSheetRows(string Sheet, int Rows);

/// <summary>A filled workbook, or the issues the data has (code, message with the sheet and cell, data path; never a value).</summary>
public sealed record ExcelTemplateResult(byte[]? Content, IReadOnlyList<ExcelSheetRows> Rows, IReadOnlyList<object> Issues);

/// <summary>
/// Excel templates (ADR 0078): a workbook designed in Excel whose text cells hold placeholders, filled by the Generate Excel step. A row with
/// <c>{{lines[].amount}}</c> repeats once per item and must be the last used row of its sheet, so no cell ever moves; the tables, charts, named ranges and
/// formats that end at it are extended. Verso calculates nothing: saved results are removed and Excel recalculates when the file opens. BCL only.
/// </summary>
public static partial class ExcelTemplate
{
    public const int MaxFileBytes = 1024 * 1024;
    public const int MaxSheets = 20;
    public const int MaxPlaceholders = 500;
    public const int MaxRows = 100_000;

    /// <summary>Cells written for repeated rows, all sheets together: keeps a wide row times a long list within the Worker's memory and time.</summary>
    public const int MaxCells = 3_000_000;
    public const long MaxOutputBytes = 25L * 1024 * 1024;
    private const int MaxProblems = 20;

    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Excel2010 = "http://schemas.microsoft.com/office/excel/2006/main";

    /// <summary>Functions that fetch something, start something or make a link out of data; compared without Excel's _xlfn. / _xlws. prefix.</summary>
    private static readonly HashSet<string> ForbiddenFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "WEBSERVICE", "RTD", "IMAGE", "HYPERLINK", "STOCKHISTORY", "CALL", "REGISTER", "REGISTER.ID", "EXEC", "EVALUATE", "SQL.REQUEST", "PY", "COPILOT", "TRANSLATE",
        "DETECTLANGUAGE", "CUBEKPIMEMBER", "CUBEMEMBER", "CUBEMEMBERPROPERTY", "CUBERANKEDMEMBER", "CUBESET", "CUBESETCOUNT", "CUBEVALUE",
    };

    private static readonly HashSet<string> SavedResults = ["numCache", "strCache", "multiLvlStrCache", "dlblRangeCache"];

    [GeneratedRegex(@"\{\{(.*?)\}\}", RegexOptions.Singleline)]
    private static partial Regex AnyToken();

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)(\[\]\.([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*))?\s*(?:\|\s*([a-z]+)\s*)?$")]
    private static partial Regex ValidToken();

    /// <param name="List">The list's path for <c>lines[].amount</c>; null for a plain field.</param>
    /// <param name="Path">The field's path: inside the item when there is a list, otherwise in the data.</param>
    private sealed record Token(string? List, string Path, string? Filter)
    {
        public string Name => List is null ? Path : $"{List}[].{Path}";
    }

    /// <summary>A cell with placeholders: literal text and tokens in order.</summary>
    /// <param name="Type">How the value is stored when the cell holds one placeholder and nothing else; null makes text.</param>
    private sealed record Placeholder(XElement Cell, string Reference, int Row, IReadOnlyList<(string? Text, Token? Token)> Parts, ExcelColumnType? Type);

    private sealed class Sheet
    {
        public required string Name { get; init; }
        public required string Part { get; init; }
        public required bool Hidden { get; init; }
        public required XElement Root { get; init; }
        public bool HasNotes { get; set; }
        public List<Placeholder> Placeholders { get; } = [];
        public int LastUsedRow { get; set; }

        /// <summary>The repeating row (1-based), 0 for none.</summary>
        public int RepeatRow { get; set; }
        public string? List { get; set; }
        public XElement? RepeatElement { get; set; }
    }

    private sealed record Model(ExcelTemplatePackage Package, string WorkbookPart, IReadOnlyList<Sheet> Sheets, IReadOnlyList<string> Problems);

    /// <summary>Checks an uploaded workbook. It is untrusted: any problem means it isn't stored.</summary>
    public static ExcelTemplateCheck Inspect(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var (model, problem) = Load(content);
        return model is null ? new ExcelTemplateCheck([], [problem!]) : new ExcelTemplateCheck(
            [.. model.Sheets.Select(s => new ExcelTemplateSheet(s.Name, s.Hidden, s.HasNotes, s.List,
                [.. s.Placeholders.SelectMany(p => p.Parts).Where(p => p.Token is not null).Select(p => p.Token!.Name).Distinct()]))],
            model.Problems.Count > MaxProblems ? [.. model.Problems.Take(MaxProblems), $"… and {model.Problems.Count - MaxProblems} more."] : model.Problems);
    }

    private static (Model? Model, string? Problem) Load(byte[] content)
    {
        if (!ExcelWorkbook.LooksLikeZip(content))
        {
            return (null, (ExcelWorkbook.ToCsv(content).Problem ?? ExcelWorkbook.Unreadable).Message); // tells an old .xls or a password-protected file apart
        }

        try
        {
            return (Analyse(content), null);
        }
        catch (ExcelWorkbook.WorkbookException ex)
        {
            return (null, ex.Problem.Message);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException or FormatException or OverflowException or ArgumentException or InvalidOperationException)
        {
            return (null, ExcelWorkbook.Unreadable.Message);
        }
    }

    // Reading and checking ---------------------------------------------------------------------------------------------

    private static Model Analyse(byte[] content)
    {
        var (package, refused) = ExcelTemplatePackage.Read(content);
        var workbookPart = package.Has("_rels/.rels")
            ? package.Document("_rels/.rels").Root!.Elements(ExcelTemplatePackage.RelNs + "Relationship")
                .Where(r => ((string?)r.Attribute("Type") ?? "").EndsWith("/officeDocument", StringComparison.Ordinal))
                .Select(r => ExcelWorkbook.Resolve("", (string?)r.Attribute("Target") ?? "")).FirstOrDefault()
            : null;
        if (refused.Count > 0)
        {
            return new Model(package, "", [], refused); // nothing else is looked at
        }

        if (workbookPart is null || !package.IsType(workbookPart, ExcelTemplatePackage.WorkbookType))
        {
            throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
        }

        var problems = new List<string>();
        var workbook = package.Document(workbookPart).Root!;
        if (workbook.Name != Main + "workbook")
        {
            return new Model(package, workbookPart, [], ["The workbook is saved as Strict Open XML. Save it as an ordinary Excel workbook (.xlsx)."]);
        }

        if ((string?)workbook.Element(Main + "workbookPr")?.Attribute("date1904") is "1" or "true")
        {
            problems.Add("The workbook uses the 1904 date system. Turn it off in Excel (File, Options, Advanced) and save it again.");
        }

        var relations = package.Relations(workbookPart);
        var strings = relations.FirstOrDefault(r => r.Type.EndsWith("/sharedStrings", StringComparison.Ordinal)) is { Part: { } stringsPart }
            ? package.Document(stringsPart).Root!.Elements(Main + "si").Select(Text).ToList() : [];
        var dateStyles = relations.FirstOrDefault(r => r.Type.EndsWith("/styles", StringComparison.Ordinal)) is { Part: { } stylesPart }
            ? DateStyles(package.Document(stylesPart).Root!) : [];

        var listed = workbook.Element(Main + "sheets")?.Elements(Main + "sheet").ToList() ?? [];
        if (listed.Count > MaxSheets)
        {
            return new Model(package, workbookPart, [], [$"The workbook has {listed.Count} sheets; at most {MaxSheets} are accepted."]);
        }

        var sheets = new List<Sheet>();
        foreach (var entry in listed)
        {
            var part = relations.FirstOrDefault(r => r.Id == (string?)entry.Attribute(ExcelTemplatePackage.OfficeRel + "id")).Part;
            if (part is null || !package.Has(part))
            {
                throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
            }

            if (package.IsType(part, ExcelTemplatePackage.WorksheetType)) // a chart sheet has no cells
            {
                sheets.Add(new Sheet
                {
                    Name = (string?)entry.Attribute("name") ?? "", Part = part, Root = package.Document(part).Root!,
                    Hidden = (string?)entry.Attribute("state") is "hidden" or "veryHidden",
                });
            }
        }

        if (sheets.Count == 0 || sheets.DistinctBy(s => s.Part, StringComparer.OrdinalIgnoreCase).Count() != sheets.Count)
        {
            throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
        }

        foreach (var sheet in sheets)
        {
            ReadSheet(package, sheet, strings, dateStyles, problems);
        }

        if (sheets.Sum(s => s.Placeholders.Count) is > MaxPlaceholders and var many)
        {
            problems.Add($"The workbook has {many} cells with placeholders; at most {MaxPlaceholders} are accepted.");
        }
        else if (sheets.All(s => s.Placeholders.Count == 0))
        {
            problems.Add("The workbook has no placeholders. Type one in a cell, such as {{customer.name}}.");
        }

        CheckElsewhere(package, workbookPart, problems);
        CheckReferences(package, workbook, sheets, problems);
        return new Model(package, workbookPart, sheets, [.. problems.Distinct()]);
    }

    private static void ReadSheet(ExcelTemplatePackage package, Sheet sheet, List<string> strings, HashSet<int> dateStyles, List<string> problems)
    {
        var data = sheet.Root.Element(Main + "sheetData") ?? throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
        var where = $"Sheet '{sheet.Name}'";
        var lists = new HashSet<string>(StringComparer.Ordinal);
        var repeating = new SortedDictionary<int, XElement>();
        var rowNumber = 0;
        foreach (var row in data.Elements(Main + "row"))
        {
            rowNumber = Position((string?)row.Attribute("r"), rowNumber);
            row.SetAttributeValue("r", rowNumber);
            var column = 0;
            foreach (var cell in row.Elements(Main + "c"))
            {
                column = ExcelFormula.Cell((string?)cell.Attribute("r") ?? "") is { } at && at.Row == rowNumber && at.Column > column ? at.Column : column + 1;
                var reference = ExcelWorkbookWriter.ColumnName(column - 1) + rowNumber.ToString(CultureInfo.InvariantCulture);
                cell.SetAttributeValue("r", reference);
                var formula = cell.Element(Main + "f");
                if (formula is not null || cell.Element(Main + "v") is not null || cell.Element(Main + "is") is not null)
                {
                    sheet.LastUsedRow = rowNumber;
                }

                if (formula is not null)
                {
                    if (formula.Value.Contains("{{", StringComparison.Ordinal))
                    {
                        problems.Add($"{where}, cell {reference}: a formula can't hold a placeholder. Put the placeholder in its own cell and point the formula at it.");
                    }

                    continue;
                }

                var text = (string?)cell.Attribute("t") switch
                {
                    "s" => int.TryParse(cell.Element(Main + "v")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < strings.Count ? strings[index] : "",
                    "inlineStr" => cell.Element(Main + "is") is { } inline ? Text(inline) : "",
                    "str" => cell.Element(Main + "v")?.Value ?? "",
                    _ => "",
                };
                if (!text.Contains("{{", StringComparison.Ordinal))
                {
                    continue;
                }

                var (placeholder, problem) = ReadCell(cell, reference, rowNumber, text);
                if (placeholder is null)
                {
                    problems.Add($"{where}, cell {reference}: {problem}");
                    continue;
                }

                if (placeholder.Type == ExcelColumnType.Date
                    && !dateStyles.Contains(int.TryParse((string?)cell.Attribute("s"), NumberStyles.None, CultureInfo.InvariantCulture, out var style) ? style : 0))
                {
                    problems.Add($"{where}, cell {reference}: the cell shows no date. Give it a date format in Excel (Format Cells), or leave out '| date'.");
                }

                sheet.Placeholders.Add(placeholder);
                foreach (var list in placeholder.Parts.Select(p => p.Token?.List).OfType<string>())
                {
                    lists.Add(list);
                    repeating[rowNumber] = row;
                }
            }
        }

        var parts = package.Relations(sheet.Part);
        sheet.HasNotes = parts.Any(p => package.IsType(p.Part, ExcelTemplatePackage.CommentsType));
        if (repeating.Count == 0)
        {
            return;
        }

        (sheet.RepeatRow, sheet.RepeatElement) = (repeating.Keys.First(), repeating.Values.First());
        sheet.List = lists.First();
        var repeat = sheet.RepeatRow;
        if (repeating.Count > 1)
        {
            problems.Add($"{where}: rows {string.Join(" and ", repeating.Keys.Take(3))} both use a list. A sheet has one repeating row.");
        }

        if (lists.Count > 1)
        {
            problems.Add($"{where}, row {repeat}: it uses two lists ({string.Join(", ", lists.Take(3))}). Put each list on its own sheet.");
        }

        if (sheet.LastUsedRow > repeat)
        {
            problems.Add($"{where}: row {sheet.LastUsedRow} is below the repeating row {repeat}. Nothing may stand below it: put totals above it or on another sheet.");
        }

        foreach (var range in sheet.Root.Descendants(Main + "mergeCell").Select(m => Rows((string?)m.Attribute("ref"))).Where(r => r.Last >= repeat))
        {
            problems.Add($"{where}: merged cells reach the repeating row {repeat} or stand below it. Unmerge them.");
            break;
        }

        foreach (var link in sheet.Root.Descendants(Main + "hyperlink").Where(l => Rows((string?)l.Attribute("ref")).Last >= repeat).Take(1))
        {
            problems.Add($"{where}: a link stands in the repeating row {repeat} or below it. Links are accepted above it.");
        }

        foreach (var table in Tables(package, sheet))
        {
            var (first, last) = Rows((string?)table.Attribute("ref"));
            if (last < repeat)
            {
                continue;
            }

            var name = (string?)table.Attribute("displayName") ?? (string?)table.Attribute("name");
            if (last > repeat || first >= repeat || (int?)table.Attribute("totalsRowCount") is > 0)
            {
                problems.Add($"{where}: the table '{name}' must have its headers above row {repeat} and end at it, without a total row.");
            }
        }

        foreach (var drawing in parts.Where(p => package.IsType(p.Part, ExcelTemplatePackage.DrawingType)))
        {
            // <xdr:from><xdr:row> counts from 0, so a value of 'repeat' is the row just below the repeating one.
            var below = package.Document(drawing.Part).Root!.Elements().Select(a => a.Elements().FirstOrDefault(e => e.Name.LocalName == "from"))
                .Any(from => from?.Elements().FirstOrDefault(e => e.Name.LocalName == "row") is { } r && (int)r >= repeat);
            if (below)
            {
                problems.Add($"{where}: a picture or chart starts below the repeating row {repeat}, where the data goes. Move it above, beside or to another sheet.");
            }
        }

        foreach (var cell in sheet.RepeatElement!.Elements(Main + "c"))
        {
            if (cell.Element(Main + "f") is not { } formula)
            {
                continue;
            }

            var reference = (string?)cell.Attribute("r");
            if (formula.Attribute("t") is not null && (string?)formula.Attribute("t") != "normal")
            {
                problems.Add($"{where}, cell {reference}: an array or shared formula can't be repeated. Type an ordinary formula in this one cell.");
            }
            else if (ExcelFormula.Scan(formula.Value).References.Any(r => r.RelativeRow))
            {
                problems.Add($"{where}, cell {reference}: a formula in the repeating row can use the table's own columns, such as [@Amount], or fixed cells, such as $B$2, but not a cell without $.");
            }
        }
    }

    /// <summary>A cell's placeholders, or why it can't be read.</summary>
    private static (Placeholder? Placeholder, string? Problem) ReadCell(XElement cell, string reference, int row, string text)
    {
        var parts = new List<(string?, Token?)>();
        var last = 0;
        foreach (Match match in AnyToken().Matches(text))
        {
            if (match.Index > last)
            {
                parts.Add((text[last..match.Index], null));
            }

            var inner = ValidToken().Match(match.Groups[1].Value);
            var filter = inner.Groups[4].Success ? inner.Groups[4].Value : null;
            if (!inner.Success || (filter is not null && !Filters.IsKnown(filter) && !ExcelRows.TypeKeys.ContainsKey(filter)))
            {
                return (null, $"'{Short(match.Value)}' isn't a placeholder Verso knows. Use {{{{customer.name}}}}, {{{{lines[].amount}}}} or {{{{lines[].date | date}}}}.");
            }

            var token = inner.Groups[2].Success ? new Token(inner.Groups[1].Value, inner.Groups[3].Value, filter) : new Token(null, inner.Groups[1].Value, filter);
            if (!DataPath.IsValid(token.Path) || (token.List is not null && !DataPath.IsValid(token.List)))
            {
                return (null, $"'{Short(match.Value)}' is too long.");
            }

            parts.Add((null, token));
            last = match.Index + match.Length;
        }

        if (last < text.Length)
        {
            parts.Add((text[last..], null));
        }

        if (parts.Any(p => p.Item1 is { } literal && (literal.Contains("{{", StringComparison.Ordinal) || literal.Contains("}}", StringComparison.Ordinal))))
        {
            return (null, "a placeholder isn't closed. Write it as {{customer.name}}.");
        }

        // Alone in its cell, a placeholder keeps the value's type (or takes the one after the bar); with another filter, or beside text, it makes text.
        ExcelColumnType? type = null;
        var alone = parts.Count(p => p.Item2 is not null || !string.IsNullOrWhiteSpace(p.Item1)) == 1;
        if (alone)
        {
            parts.RemoveAll(p => p.Item2 is null);
            var filter = parts[0].Item2!.Filter;
            type = filter is null ? ExcelColumnType.Auto : ExcelRows.TypeKeys.TryGetValue(filter, out var named) ? named : null;
        }
        else if (parts.FirstOrDefault(p => p.Item2?.Filter is { } f && !Filters.IsKnown(f)).Item2 is { } typed)
        {
            return (null, $"'| {typed.Filter}' works only when the placeholder is alone in its cell.");
        }

        return (new Placeholder(cell, reference, row, parts, type), null);
    }

    /// <summary>
    /// A placeholder anywhere but in a cell would be sent to the customer as it is typed. What a chart or a linked text box saved from its cells doesn't
    /// count: Excel keeps a copy of their placeholders there, and filling the workbook removes it.
    /// </summary>
    private static void CheckElsewhere(ExcelTemplatePackage package, string workbookPart, List<string> problems)
    {
        var outside = package.PartsOf(ExcelTemplatePackage.ChartType).Concat(package.PartsOf(ExcelTemplatePackage.DrawingType)).Concat(package.PartsOf(ExcelTemplatePackage.CommentsType))
            .Concat(package.PartsOf(ExcelTemplatePackage.TableType)).Append(workbookPart).Select(p => package.Document(p).Root!)
            .Concat(package.PartsOf(ExcelTemplatePackage.WorksheetType).SelectMany(p => package.Document(p).Root!.Elements(Main + "headerFooter")));
        if (outside.Any(e => e.DescendantNodesAndSelf().OfType<XText>().Any(t => t.Value.Contains("{{", StringComparison.Ordinal) && !t.Ancestors().Any(a => SavedResults.Contains(a.Name.LocalName) || (string?)a.Attribute("textlink") is { Length: > 0 }))
            || e.DescendantsAndSelf().Attributes().Any(a => a.Value.Contains("{{", StringComparison.Ordinal))))
        {
            problems.Add("A placeholder stands outside the cells: in a chart, text box, note, table heading, sheet name, or page header or footer. Placeholders work in cells only.");
        }
    }

    /// <summary>
    /// Every formula of the workbook: none may fetch or start something, and none may point at the rows the data fills, because an ordinary range isn't
    /// extended and would add up the first item only. Charts and plain named ranges that end there are extended instead.
    /// </summary>
    private static void CheckReferences(ExcelTemplatePackage package, XElement workbook, List<Sheet> sheets, List<string> problems)
    {
        // 'copies': how many rows further down a shared formula is reused; its relative references move with it.
        void Check(string where, string formula, Sheet? home, bool extended, int copies = 0)
        {
            var scan = ExcelFormula.Scan(formula);
            if (scan.StartsProgram || scan.Functions.FirstOrDefault(IsForbidden) is not null)
            {
                var name = scan.Functions.FirstOrDefault(IsForbidden);
                problems.Add(name is null ? $"{where}: the formula starts another program (DDE)." : $"{where}: the function {Plain(name)} isn't accepted, because it reaches outside the workbook.");
            }

            foreach (var reference in scan.References)
            {
                var target = Targets(reference, sheets, home)
                    .FirstOrDefault(s => !reference.WholeColumns && reference.LastRow + (reference.RelativeRow ? copies : 0) >= s.RepeatRow);
                if (target is null || (extended && reference.LastRow == target.RepeatRow))
                {
                    continue;
                }

                problems.Add(extended
                    ? $"{where}: {Short(reference.Text)} reaches below the repeating row {target.RepeatRow} of sheet '{target.Name}'. Let it end at that row."
                    : $"{where}: {Short(reference.Text)} points at the repeating row {target.RepeatRow} of sheet '{target.Name}' and would not grow with it. Format the rows as a table and use its column, such as SUM(Lines[Amount]).");
                break;
            }
        }

        foreach (var sheet in sheets)
        {
            foreach (var cell in sheet.Root.Element(Main + "sheetData")!.Elements(Main + "row").Elements(Main + "c"))
            {
                if (cell.Element(Main + "f") is { } f)
                {
                    Check($"Sheet '{sheet.Name}', cell {(string?)cell.Attribute("r")}", f.Value, sheet, extended: false,
                        f.Attribute("ref") is { } shared && Rows(shared.Value) is var (first, last) ? last - first : 0);
                }
            }

            // Conditional formats and data validation: relative cells follow each row by themselves, so only fixed ones are checked.
            foreach (var formula in sheet.Root.Descendants().Where(e => e.Name == Main + "formula" || e.Name == Main + "formula1" || e.Name == Main + "formula2"
                || (e.Name == Excel2010 + "f" && e.Ancestors().Any(a => a.Name.LocalName is "conditionalFormatting" or "dataValidation"))))
            {
                var where = $"Sheet '{sheet.Name}', a conditional format or data validation";
                Check(where, ExcelFormula.Rewrite(formula.Value, r => r.RelativeRow ? "x" : r.Text), sheet, extended: false);
            }

            foreach (var sparkline in sheet.Root.Descendants().Where(e => e.Name.LocalName == "sparkline"))
            {
                if (sheet.RepeatRow > 0 && Rows(sparkline.Elements().FirstOrDefault(e => e.Name.LocalName == "sqref")?.Value).Last >= sheet.RepeatRow)
                {
                    problems.Add($"Sheet '{sheet.Name}': a sparkline stands in the repeating row {sheet.RepeatRow}. Put it above.");
                }

                Check($"Sheet '{sheet.Name}', a sparkline", sparkline.Elements().FirstOrDefault(e => e.Name.LocalName == "f")?.Value ?? "", sheet, extended: true);
            }

            foreach (var table in Tables(package, sheet))
            {
                foreach (var formula in table.Descendants().Where(e => e.Name.LocalName is "calculatedColumnFormula" or "totalsRowFormula"))
                {
                    Check($"Sheet '{sheet.Name}', table '{(string?)table.Attribute("displayName")}'", formula.Value, sheet, extended: false);
                }
            }
        }

        foreach (var name in workbook.Element(Main + "definedNames")?.Elements(Main + "definedName") ?? [])
        {
            Check($"The name '{(string?)name.Attribute("name")}'", name.Value, null, extended: ExcelFormula.Scan(name.Value).OnlyReferences);
        }

        foreach (var formula in package.PartsOf(ExcelTemplatePackage.ChartType).SelectMany(p => ChartFormulas(package.Document(p))))
        {
            // The name of a series is one cell; its values and categories are ranges.
            Check("A chart", formula.Value, null, extended: !IsSeriesName(formula));
        }

        foreach (var linked in package.PartsOf(ExcelTemplatePackage.DrawingType).SelectMany(p => package.Document(p).Descendants().Attributes("textlink")).Where(a => a.Value.Length > 0))
        {
            Check("A text box", linked.Value, null, extended: false);
        }
    }

    private static bool IsForbidden(string function) => ForbiddenFunctions.Contains(Plain(function)) || function.StartsWith("_xll.", StringComparison.OrdinalIgnoreCase);

    private static string Plain(string function) => function[(function.LastIndexOf("_xl", StringComparison.OrdinalIgnoreCase) is var at and >= 0 ? function.IndexOf('.', at) + 1 : 0)..];

    /// <summary>The sheets with a repeating row a reference points at: the one it names, both ends' worth for a 3-D reference, or the one it stands on.</summary>
    private static IEnumerable<Sheet> Targets(FormulaReference reference, IReadOnlyList<Sheet> sheets, Sheet? home) => sheets.Where(s => s.RepeatRow > 0
        && (reference.Sheet is null ? s == home : reference.Sheet.Contains(':', StringComparison.Ordinal) || string.Equals(reference.Sheet, s.Name, StringComparison.OrdinalIgnoreCase)));

    private static IEnumerable<XElement> ChartFormulas(XDocument chart) => chart.Descendants().Where(e => e.Name.LocalName == "f" && !e.HasElements);

    private static bool IsSeriesName(XElement formula) => formula.Parent?.Parent?.Name.LocalName == "tx";

    private static IEnumerable<XElement> Tables(ExcelTemplatePackage package, Sheet sheet) =>
        package.Relations(sheet.Part).Where(p => package.IsType(p.Part, ExcelTemplatePackage.TableType)).Select(p => package.Document(p.Part).Root!);

    // Filling ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The workbook with the run's data in it. <see cref="ExcelTemplateResult.Content"/> is null when the data can't fill it (issues) and the whole call
    /// answers null when the template itself can't be used, which an upload already refused.
    /// </summary>
    public static ExcelTemplateResult? Fill(byte[] template, JsonElement data, FormatOptions formats, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        var (model, _) = Load(template);
        if (model is null || model.Problems.Count > 0)
        {
            return null;
        }

        var issues = new List<object>();
        var items = new Dictionary<Sheet, JsonElement[]>();
        foreach (var sheet in model.Sheets.Where(s => s.RepeatRow > 0))
        {
            items[sheet] = List(data, sheet, issues);
        }

        var total = items.Values.Sum(i => (long)i.Length);
        if (total > MaxRows)
        {
            return new ExcelTemplateResult(null, [], [Issue("excel.too_many_rows", $"The lists have {total:N0} items together; a workbook holds at most {MaxRows:N0} rows.", items.Keys.First().List!)]);
        }

        if (items.Sum(i => (long)i.Value.Length * i.Key.RepeatElement!.Elements(Main + "c").Count()) > MaxCells)
        {
            return new ExcelTemplateResult(null, [], [Issue("excel.too_many_rows", $"The repeated rows would have more than {MaxCells:N0} cells.", items.Keys.First().List!)]);
        }

        // Everything is worked out before anything is written, so a value that doesn't fit stops the step with every issue listed.
        foreach (var sheet in model.Sheets)
        {
            foreach (var placeholder in sheet.Placeholders.Where(p => p.Row != sheet.RepeatRow))
            {
                SetCell(placeholder.Cell, Value(placeholder, data, null, 0, sheet, formats, issues));
            }
        }

        foreach (var (sheet, list) in items)
        {
            for (var i = 0; i < list.Length && issues.Count < ExcelRows.MaxIssues; i++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var placeholder in sheet.Placeholders.Where(p => p.Row == sheet.RepeatRow))
                {
                    Value(placeholder, data, list[i], i + 1, sheet, formats, issues);
                }
            }
        }

        if (issues.Count > 0)
        {
            return new ExcelTemplateResult(null, [], [.. issues.Take(ExcelRows.MaxIssues)]);
        }

        var ends = items.ToDictionary(i => i.Key, i => i.Key.RepeatRow + Math.Max(i.Value.Length, 1) - 1);
        Extend(model, ends);
        ForgetResults(model);
        var streamed = items.ToDictionary(i => i.Key.Part, i => (Action<XmlWriter>)(writer => WriteSheet(writer, i.Key, i.Value, data, formats, ct)), StringComparer.OrdinalIgnoreCase);
        var content = model.Package.Write(streamed, MaxOutputBytes);
        return content.LongLength > MaxOutputBytes
            ? new ExcelTemplateResult(null, [], [Issue("excel.too_large", $"The finished workbook is larger than {MaxOutputBytes / (1024 * 1024)} MB.", "")])
            : new ExcelTemplateResult(content, [.. items.Select(i => new ExcelSheetRows(i.Key.Name, i.Value.Length))], []);
    }

    private static JsonElement[] List(JsonElement data, Sheet sheet, List<object> issues)
    {
        var path = sheet.List!;
        if (!DataPath.TryResolve(data, path, out var list))
        {
            Add(issues, Issue("excel.list_missing", $"Sheet '{Short(sheet.Name)}': the data has no list at '{Short(path)}'.", path));
            return [];
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            Add(issues, Issue("excel.list_invalid", $"Sheet '{Short(sheet.Name)}': '{Short(path)}' is not a list.", path));
            return [];
        }

        var items = list.EnumerateArray().ToArray();
        if (Array.FindIndex(items, i => i.ValueKind != JsonValueKind.Object) is >= 0 and var bad)
        {
            Add(issues, Issue("excel.row_invalid", $"Item {bad + 1} of '{Short(path)}' is not an object with fields.", path));
            return [];
        }

        return items;
    }

    /// <summary>What a cell gets. A missing value is empty in a repeated row (the item doesn't have it) and an issue elsewhere; null is always empty.</summary>
    private static ExcelCell Value(Placeholder placeholder, JsonElement data, JsonElement? item, int number, Sheet sheet, FormatOptions formats, List<object> issues)
    {
        void Report(string code, string why, Token token)
        {
            var at = item is null ? "" : $", item {number}";
            Add(issues, Issue(code, $"Sheet '{Short(sheet.Name)}', cell {placeholder.Reference}{at} ({Short(token.Name)}): {why}.", token.Name));
        }

        bool Find(Token token, out JsonElement value)
        {
            if (DataPath.TryResolve(token.List is null ? data : item!.Value, token.Path, out value))
            {
                return true;
            }

            if (token.List is null && !IsNull(data, token.Path))
            {
                Report("excel.value_missing", "the data has no such value", token);
            }

            return false;
        }

        if (placeholder.Type is { } type)
        {
            var token = placeholder.Parts[0].Token!;
            if (!Find(token, out var value))
            {
                return ExcelCell.Empty;
            }

            var (cell, code, why) = ExcelRows.Convert(value, type);
            if (code is not null)
            {
                Report(code, why!, token);
            }

            return cell;
        }

        var text = new StringBuilder();
        foreach (var (literal, token) in placeholder.Parts)
        {
            if (token is null)
            {
                text.Append(literal);
                continue;
            }

            if (!Find(token, out var value))
            {
                continue;
            }

            if (!Filters.TryGetScalarText(value, out var plain))
            {
                Report("excel.value_not_scalar", "the value is a group or a list, not a single value", token);
            }
            else if (token.Filter is null)
            {
                text.Append(plain);
            }
            else if (Filters.TryApply(token.Filter, value, out var formatted, formats))
            {
                text.Append(formatted);
            }
            else
            {
                Report("excel.value_invalid", $"the value can't be written as '{token.Filter}'", token);
            }
        }

        if (text.Length > ExcelWorkbookWriter.MaxCellTextLength)
        {
            Report("excel.value_too_long", $"the text is longer than {ExcelWorkbookWriter.MaxCellTextLength:N0} characters", placeholder.Parts.First(p => p.Token is not null).Token!);
            return ExcelCell.Empty;
        }

        return text.Length == 0 ? ExcelCell.Empty : ExcelCell.FromText(text.ToString());
    }

    /// <summary>The path, or a group on the way to it, is there and null: the data says "no value", which is not the same as leaving it out.</summary>
    private static bool IsNull(JsonElement data, string path)
    {
        foreach (var segment in path.Split('.'))
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(segment, out data))
            {
                return false;
            }

            if (data.ValueKind == JsonValueKind.Null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Puts a value in a cell and keeps its style. Text is stored as text whatever it starts with, never as a formula.</summary>
    private static void SetCell(XElement cell, ExcelCell value)
    {
        cell.Elements().Where(e => e.Name.LocalName != "extLst").ToList().ForEach(e => e.Remove());
        cell.Attribute("t")?.Remove();
        switch (value.Kind)
        {
            case ExcelCellKind.Empty:
                break;
            case ExcelCellKind.Text:
                cell.SetAttributeValue("t", "inlineStr");
                cell.AddFirst(new XElement(Main + "is", new XElement(Main + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), ExcelWorkbookWriter.Sanitize(value.Text))));
                break;
            case ExcelCellKind.Boolean:
                cell.SetAttributeValue("t", "b");
                cell.AddFirst(new XElement(Main + "v", value.Flag ? "1" : "0"));
                break;
            default:
                cell.AddFirst(new XElement(Main + "v", value.Number.ToString("R", CultureInfo.InvariantCulture)));
                break;
        }
    }

    /// <summary>Writes a sheet with its repeated rows one by one: 100,000 rows are never all in memory as XML.</summary>
    private static void WriteSheet(XmlWriter writer, Sheet sheet, JsonElement[] items, JsonElement data, FormatOptions formats, CancellationToken ct)
    {
        var byCell = sheet.Placeholders.Where(p => p.Row == sheet.RepeatRow).ToDictionary(p => p.Reference, StringComparer.Ordinal);
        var ignored = new List<object>(); // the values were all checked before writing began

        IEnumerable<XElement> Rows()
        {
            foreach (var row in sheet.Root.Element(Main + "sheetData")!.Elements(Main + "row").Where(r => (int)r.Attribute("r")! < sheet.RepeatRow))
            {
                yield return row;
            }

            for (var i = 0; i < Math.Max(items.Length, 1); i++)
            {
                ct.ThrowIfCancellationRequested();
                var number = sheet.RepeatRow + i;
                var row = new XElement(sheet.RepeatElement!);
                row.SetAttributeValue("r", number);
                foreach (var cell in row.Elements(Main + "c"))
                {
                    var reference = (string)cell.Attribute("r")!;
                    if (byCell.TryGetValue(reference, out var placeholder))
                    {
                        // An empty list leaves one blank row, because a table needs one.
                        SetCell(cell, items.Length == 0 ? ExcelCell.Empty : Value(placeholder, data, items[i], i + 1, sheet, formats, ignored));
                    }

                    cell.SetAttributeValue("r", reference.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9') + number.ToString(CultureInfo.InvariantCulture));
                }

                yield return row;
            }
        }

        new XStreamingElement(sheet.Root.Name, sheet.Root.Attributes(),
            sheet.Root.Elements().Select(e => e.Name == Main + "sheetData" ? (object)new XStreamingElement(e.Name, e.Attributes(), Rows()) : e)).WriteTo(writer);
    }

    /// <summary>Lets everything that ends at a repeating row end at its last copy: tables, charts, named ranges, conditional formats, data validation.</summary>
    private static void Extend(Model model, Dictionary<Sheet, int> ends)
    {
        string Longer(string formula) => ExcelFormula.Rewrite(formula,
            r => Targets(r, model.Sheets, null).FirstOrDefault(s => !r.WholeColumns && r.LastRow == s.RepeatRow) is { } sheet ? r.EndingAt(ends[sheet]) : r.Text);

        foreach (var (sheet, end) in ends)
        {
            // A range such as "A6:D6"; "A6:D6 F6" for the lists of ranges formats use.
            string Ranges(string text) => string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(r => ExcelFormula.Rewrite(r, x => !x.WholeColumns && x.FirstRow <= sheet.RepeatRow && x.LastRow >= sheet.RepeatRow && x.LastRow < end ? x.EndingAt(end) : x.Text)));

            foreach (var table in Tables(model.Package, sheet).Where(t => Rows((string?)t.Attribute("ref")).Last == sheet.RepeatRow))
            {
                foreach (var range in table.DescendantsAndSelf().Attributes("ref"))
                {
                    range.Value = Ranges(range.Value);
                }
            }

            foreach (var range in sheet.Root.Descendants().Where(e => e.Name.LocalName is "conditionalFormatting" or "dataValidation" or "ignoredError" or "protectedRange").Attributes("sqref"))
            {
                range.Value = Ranges(range.Value);
            }

            foreach (var range in sheet.Root.Descendants(Excel2010 + "sqref").Where(e => e.Parent?.Name.LocalName != "sparkline"))
            {
                range.Value = Ranges(range.Value);
            }

            foreach (var range in sheet.Root.Elements().Where(e => e.Name.LocalName is "autoFilter" or "dimension").Attributes("ref"))
            {
                range.Value = Ranges(range.Value);
            }
        }

        foreach (var name in model.Package.Document(model.WorkbookPart).Root!.Elements(Main + "definedNames").Elements(Main + "definedName").Where(n => ExcelFormula.Scan(n.Value).OnlyReferences))
        {
            name.Value = Longer(name.Value);
        }

        foreach (var formula in model.Package.PartsOf(ExcelTemplatePackage.ChartType).SelectMany(p => ChartFormulas(model.Package.Document(p))).Where(f => !IsSeriesName(f)).ToList())
        {
            formula.Value = Longer(formula.Value);
        }

        foreach (var formula in model.Sheets.SelectMany(s => s.Root.Descendants().Where(e => e.Name.LocalName == "sparkline")).Elements().Where(e => e.Name.LocalName == "f").ToList())
        {
            formula.Value = Longer(formula.Value);
        }
    }

    /// <summary>Removes what Excel had calculated from the template's own cells, clears the placeholder texts and asks Excel to calculate when the file opens.</summary>
    private static void ForgetResults(Model model)
    {
        foreach (var cell in model.Sheets.SelectMany(s => s.Root.Element(Main + "sheetData")!.Elements(Main + "row").Elements(Main + "c")).Where(c => c.Element(Main + "f") is not null))
        {
            cell.Element(Main + "v")?.Remove();
            cell.Attribute("t")?.Remove();
        }

        foreach (var chart in model.Package.PartsOf(ExcelTemplatePackage.ChartType))
        {
            model.Package.Document(chart).Descendants().Where(e => SavedResults.Contains(e.Name.LocalName)).ToList().ForEach(e => e.Remove());
        }

        foreach (var strings in model.Package.Relations(model.WorkbookPart).Where(r => r.Type.EndsWith("/sharedStrings", StringComparison.Ordinal)))
        {
            foreach (var item in model.Package.Document(strings.Part).Root!.Elements(Main + "si").Where(i => Text(i).Contains("{{", StringComparison.Ordinal)).ToList())
            {
                item.ReplaceNodes(new XElement(Main + "t"));
            }
        }

        // A text box that shows a cell keeps the text it last showed.
        foreach (var shown in model.Package.PartsOf(ExcelTemplatePackage.DrawingType).SelectMany(p => model.Package.Document(p).Descendants())
            .Where(e => (string?)e.Attribute("textlink") is { Length: > 0 }).Descendants().Where(e => e.Name.LocalName == "t" && !e.HasElements).ToList())
        {
            shown.Value = "";
        }

        // The people who wrote the notes; the notes themselves stay.
        foreach (var author in model.Package.PartsOf(ExcelTemplatePackage.CommentsType).SelectMany(p => model.Package.Document(p).Descendants(Main + "author")).ToList())
        {
            author.Value = "";
        }

        var workbook = model.Package.Document(model.WorkbookPart).Root!;
        var calculation = workbook.Element(Main + "calcPr");
        if (calculation is null)
        {
            calculation = new XElement(Main + "calcPr");
            (workbook.Element(Main + "definedNames") ?? workbook.Element(Main + "sheets"))!.AddAfterSelf(calculation);
        }

        calculation.Attribute("calcMode")?.Remove(); // "manual" would leave the totals empty
        calculation.SetAttributeValue("fullCalcOnLoad", "1");
    }

    // Small things -----------------------------------------------------------------------------------------------------

    private static int Position(string? row, int previous) =>
        int.TryParse(row, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > previous ? number
        : row is null ? previous + 1 : throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);

    /// <summary>The first and last row of a range such as <c>A5:D6</c> (or several separated by spaces); 0 when there is none.</summary>
    private static (int First, int Last) Rows(string? range)
    {
        var references = (range ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).SelectMany(r => ExcelFormula.Scan(r).References).ToList();
        return references.Count == 0 ? (0, 0) : (references.Min(r => r.FirstRow), references.Max(r => r.LastRow));
    }

    /// <summary>The text of a shared or inline string: its runs joined, without the reading hints of East Asian text.</summary>
    private static string Text(XElement item) =>
        string.Concat(item.Descendants(Main + "t").Where(t => t.Parent!.Name != Main + "rPh").Select(t => t.Value));

    private static HashSet<int> DateStyles(XElement styles)
    {
        var custom = styles.Element(Main + "numFmts")?.Elements(Main + "numFmt")
            .GroupBy(f => (int?)f.Attribute("numFmtId") ?? 0).ToDictionary(g => g.Key, g => ExcelWorkbook.IsDateFormat((string?)g.First().Attribute("formatCode") ?? "")) ?? [];
        return styles.Element(Main + "cellXfs")?.Elements(Main + "xf").Select((xf, index) => (Format: (int?)xf.Attribute("numFmtId") ?? 0, index))
            .Where(x => custom.TryGetValue(x.Format, out var date) ? date : ExcelWorkbook.IsBuiltInDate(x.Format)).Select(x => x.index).ToHashSet() ?? [];
    }

    private static void Add(List<object> issues, object issue)
    {
        if (issues.Count < ExcelRows.MaxIssues)
        {
            issues.Add(issue);
        }
    }

    private static object Issue(string code, string message, string field) => new { code, message, field };

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
