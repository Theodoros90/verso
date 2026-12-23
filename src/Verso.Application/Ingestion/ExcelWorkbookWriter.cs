using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Verso.Application.Ingestion;

public enum ExcelCellKind
{
    Empty,
    Text,
    Number,
    Boolean,
    Date,
    DateTime,
}

/// <summary>One cell to write. <see cref="Text"/> is always stored as a text cell, never as a formula, whatever it starts with.</summary>
public readonly record struct ExcelCell(ExcelCellKind Kind, string Text = "", double Number = 0, bool Flag = false)
{
    public static ExcelCell Empty => default;

    public static ExcelCell FromText(string text) => new(ExcelCellKind.Text, text);

    public static ExcelCell FromNumber(double value) => new(ExcelCellKind.Number, Number: value);

    public static ExcelCell FromBoolean(bool value) => new(ExcelCellKind.Boolean, Flag: value);

    /// <summary>A date (or date and time) as Excel's serial number. False for a moment Excel can't show (before 1900-03-01 or after 9999-12-31).</summary>
    public static bool TryDate(DateTime moment, bool withTime, out ExcelCell cell)
    {
        cell = default;
        if (moment < new DateTime(1900, 3, 1) || moment > new DateTime(9999, 12, 31, 23, 59, 59))
        {
            return false;
        }

        var serial = (moment - new DateTime(1899, 12, 30)).TotalDays;
        cell = new ExcelCell(withTime ? ExcelCellKind.DateTime : ExcelCellKind.Date, Number: serial);
        return true;
    }

    private static readonly string[] DateFormats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"];

    /// <summary>Reads <c>yyyy-mm-dd</c>, optionally followed by a time (<c>THH:mm[:ss]</c>), as a date cell.</summary>
    public static bool TryParseDate(string text, out ExcelCell cell)
    {
        cell = default;
        return DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment)
            && TryDate(moment, text.Length > 10, out cell);
    }
}

/// <summary>
/// Writes Excel workbooks (.xlsx, Office Open XML) for the Generate Excel and Add rows to Excel steps (ADR 0065). Built on the BCL only
/// (System.IO.Compression and System.Xml): no package. Text is stored as a plain text cell, never a formula, so a value such as
/// <c>=1+1</c> or <c>@SUM(A1)</c> opens as the text it is. No macros, no external links, no formulas.
/// </summary>
public static class ExcelWorkbookWriter
{
    public const int MaxCellTextLength = 32_767;
    public const int MaxSheetNameLength = 31;
    public const int MaxColumns = 50;

    /// <summary>The most rows one sheet written by Verso holds (a new workbook, or an existing one after rows were added), header included.</summary>
    public const int MaxRows = 100_000;

    /// <summary>The largest sheet part rows are added to: the sheet is loaded whole to be rewritten.</summary>
    public const long MaxAppendSheetBytes = 16L * 1024 * 1024;

    private static readonly System.Buffers.SearchValues<char> SheetNameForbidden = System.Buffers.SearchValues.Create("[]:*?/\\");

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const int DateStyle = 1;
    private const int DateTimeStyle = 2;
    private const int HeaderStyle = 3;

    /// <summary>A sheet name Excel accepts: 1 to 31 characters, none of <c>[ ] : * ? / \</c>, not starting or ending with an apostrophe.</summary>
    public static string? ValidateSheetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxSheetNameLength)
        {
            return $"The sheet name is 1 to {MaxSheetNameLength} characters.";
        }

        if (name.AsSpan().IndexOfAny(SheetNameForbidden) >= 0 || name[0] == '\'' || name[^1] == '\'' || name.Any(char.IsControl))
        {
            return "The sheet name can't contain [ ] : * ? / \\ or start or end with an apostrophe.";
        }

        return null;
    }

    /// <summary>A new workbook with one sheet: a bold header row (frozen) and the rows below it.</summary>
    public static byte[] Create(string sheetName, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<ExcelCell>> rows)
    {
        var width = Math.Max(headers.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count));
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            Entry(zip, "[Content_Types].xml", w =>
            {
                w.WriteStartElement("Types", "http://schemas.openxmlformats.org/package/2006/content-types");
                Default(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
                Default(w, "xml", "application/xml");
                Override(w, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
                Override(w, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
                Override(w, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
                w.WriteEndElement();
            });
            Entry(zip, "_rels/.rels", w =>
            {
                w.WriteStartElement("Relationships", PackageRel);
                Relation(w, "rId1", Rel + "/officeDocument", "xl/workbook.xml");
                w.WriteEndElement();
            });
            Entry(zip, "xl/workbook.xml", w =>
            {
                w.WriteStartElement("workbook", Main);
                w.WriteAttributeString("xmlns", "r", null, Rel);
                w.WriteStartElement("sheets");
                w.WriteStartElement("sheet");
                w.WriteAttributeString("name", Sanitize(sheetName));
                w.WriteAttributeString("sheetId", "1");
                w.WriteAttributeString("id", Rel, "rId1");
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteEndElement();
            });
            Entry(zip, "xl/_rels/workbook.xml.rels", w =>
            {
                w.WriteStartElement("Relationships", PackageRel);
                Relation(w, "rId1", Rel + "/worksheet", "worksheets/sheet1.xml");
                Relation(w, "rId2", Rel + "/styles", "styles.xml");
                w.WriteEndElement();
            });
            Entry(zip, "xl/styles.xml", WriteStyles);
            Entry(zip, "xl/worksheets/sheet1.xml", w =>
            {
                var lastRow = rows.Count + (headers.Count > 0 ? 1 : 0);
                w.WriteStartElement("worksheet", Main);
                w.WriteStartElement("dimension");
                w.WriteAttributeString("ref", width == 0 ? "A1" : $"A1:{ColumnName(width - 1)}{Math.Max(lastRow, 1)}");
                w.WriteEndElement();
                if (headers.Count > 0)
                {
                    w.WriteStartElement("sheetViews");
                    w.WriteStartElement("sheetView");
                    w.WriteAttributeString("workbookViewId", "0");
                    w.WriteStartElement("pane");
                    w.WriteAttributeString("ySplit", "1");
                    w.WriteAttributeString("topLeftCell", "A2");
                    w.WriteAttributeString("activePane", "bottomLeft");
                    w.WriteAttributeString("state", "frozen");
                    w.WriteEndElement();
                    w.WriteEndElement();
                    w.WriteEndElement();
                }

                if (width > 0)
                {
                    w.WriteStartElement("cols");
                    w.WriteStartElement("col");
                    w.WriteAttributeString("min", "1");
                    w.WriteAttributeString("max", width.ToString(CultureInfo.InvariantCulture));
                    w.WriteAttributeString("width", "22");
                    w.WriteAttributeString("customWidth", "1");
                    w.WriteEndElement();
                    w.WriteEndElement();
                }

                w.WriteStartElement("sheetData");
                var number = 0;
                if (headers.Count > 0)
                {
                    WriteRow(w, ++number, [.. headers.Select(ExcelCell.FromText)], DateStyle, DateTimeStyle, HeaderStyle);
                }

                foreach (var row in rows)
                {
                    WriteRow(w, ++number, row, DateStyle, DateTimeStyle, 0);
                }

                w.WriteEndElement();
                w.WriteEndElement();
            });
        }

        return memory.ToArray();
    }

    /// <summary>
    /// Adds <paramref name="rows"/> below the last row of the first visible sheet of <paramref name="workbook"/>, from column A, as the cells are given.
    /// A sheet with no values first gets <paramref name="headersWhenEmpty"/> as its first row. Everything else in the file is kept as it was: other sheets,
    /// styles, shared strings, column widths, merged cells. A table (Format as Table) is not stretched to the new rows, and no formula is calculated.
    /// </summary>
    public static (byte[]? Content, WorkbookProblem? Problem) AppendRows(byte[] workbook, IReadOnlyList<string> headersWhenEmpty, IReadOnlyList<IReadOnlyList<ExcelCell>> rows)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        if (!ExcelWorkbook.LooksLikeZip(workbook))
        {
            return (null, ExcelWorkbook.ToCsv(workbook).Problem ?? ExcelWorkbook.Unreadable);
        }

        try
        {
            using var memory = new MemoryStream();
            memory.Write(workbook);
            memory.Position = 0;
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Update, leaveOpen: true))
            {
                if (zip.Entries.Count > ExcelWorkbook.MaxEntries)
                {
                    return (null, ExcelWorkbook.TooLarge("has too many parts"));
                }

                var location = ExcelWorkbook.Locate(zip);
                if (location is null || zip.GetEntry(location.SheetPath) is not { } sheetEntry)
                {
                    return (null, new("workbook.empty", "The workbook has no sheet to add rows to."));
                }

                XDocument sheet;
                using (var reader = ExcelWorkbook.Open(zip, location.SheetPath, MaxAppendSheetBytes, required: true)!)
                {
                    sheet = XDocument.Load(reader);
                }

                var ns = sheet.Root?.Name.Namespace ?? XNamespace.None;
                if (sheet.Root is null || sheet.Root.Name.LocalName != "worksheet" || sheet.Root.Element(ns + "sheetData") is not { } data)
                {
                    return (null, ExcelWorkbook.Unreadable);
                }

                var existing = data.Elements(ns + "row").ToList();
                var lastRow = existing.Count == 0 ? 0 : existing.Max(r => int.TryParse((string?)r.Attribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0);
                lastRow = Math.Max(lastRow, existing.Count);
                var hasValues = existing.Any(r => r.Elements(ns + "c").Any(c => c.Element(ns + "v") is not null || c.Element(ns + "is") is not null));
                var writeHeaders = !hasValues && headersWhenEmpty.Count > 0;
                var adding = rows.Count + (writeHeaders ? 1 : 0);
                if (lastRow + adding > MaxRows)
                {
                    return (null, ExcelWorkbook.TooLarge($"would have more than {MaxRows:N0} rows"));
                }

                int dateStyle = 0, dateTimeStyle = 0;
                if (rows.Any(r => r.Any(c => c.Kind is ExcelCellKind.Date or ExcelCellKind.DateTime)))
                {
                    if (location.StylesPath is null || zip.GetEntry(location.StylesPath) is null)
                    {
                        return (null, new("workbook.unsupported", "The workbook has no cell styles, so dates can't be added to it."));
                    }

                    (dateStyle, dateTimeStyle) = AddDateStyles(zip, location.StylesPath);
                }

                var next = lastRow;
                var width = Math.Max(headersWhenEmpty.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count));
                void Add(IReadOnlyList<ExcelCell> cells, int style)
                {
                    next++;
                    data.Add(RowElement(ns, next, cells, dateStyle, dateTimeStyle, style));
                }

                if (writeHeaders)
                {
                    Add([.. headersWhenEmpty.Select(ExcelCell.FromText)], 0);
                }

                foreach (var row in rows)
                {
                    Add(row, 0);
                }

                if (sheet.Root.Element(ns + "dimension") is { } dimension)
                {
                    var current = ((string?)dimension.Attribute("ref") ?? "A1").Split(':')[^1];
                    var letters = new string(current.TakeWhile(char.IsAsciiLetter).ToArray());
                    var widest = Math.Max(width - 1, letters.Length == 0 ? 0 : ColumnIndex(letters));
                    dimension.SetAttributeValue("ref", $"A1:{ColumnName(widest)}{next}");
                }

                sheetEntry.Delete();
                var rewritten = zip.CreateEntry(location.SheetPath, CompressionLevel.Optimal);
                using (var stream = rewritten.Open())
                using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false }))
                {
                    sheet.Save(writer);
                }
            }

            return (memory.ToArray(), null);
        }
        catch (ExcelWorkbook.WorkbookException ex)
        {
            return (null, ex.Problem);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException or FormatException or OverflowException or ArgumentException)
        {
            return (null, ExcelWorkbook.Unreadable);
        }
    }

    // Cells ------------------------------------------------------------------------------------------------------------

    private static void WriteRow(XmlWriter w, int number, IReadOnlyList<ExcelCell> cells, int dateStyle, int dateTimeStyle, int textStyle)
    {
        RowElement(XNamespace.Get(Main), number, cells, dateStyle, dateTimeStyle, textStyle).WriteTo(w);
    }

    private static XElement RowElement(XNamespace ns, int number, IReadOnlyList<ExcelCell> cells, int dateStyle, int dateTimeStyle, int textStyle)
    {
        var row = new XElement(ns + "row", new XAttribute("r", number));
        for (var i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            if (cell.Kind == ExcelCellKind.Empty)
            {
                continue;
            }

            var reference = new XAttribute("r", ColumnName(i) + number.ToString(CultureInfo.InvariantCulture));
            var element = new XElement(ns + "c", reference);
            switch (cell.Kind)
            {
                case ExcelCellKind.Text:
                    element.Add(new XAttribute("t", "inlineStr"));
                    if (textStyle > 0)
                    {
                        element.Add(new XAttribute("s", textStyle));
                    }

                    element.Add(new XElement(ns + "is", new XElement(ns + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), Sanitize(cell.Text))));
                    break;
                case ExcelCellKind.Number:
                    element.Add(new XElement(ns + "v", cell.Number.ToString("R", CultureInfo.InvariantCulture)));
                    break;
                case ExcelCellKind.Boolean:
                    element.Add(new XAttribute("t", "b"), new XElement(ns + "v", cell.Flag ? "1" : "0"));
                    break;
                default:
                    element.Add(new XAttribute("s", cell.Kind == ExcelCellKind.Date ? dateStyle : dateTimeStyle),
                        new XElement(ns + "v", cell.Number.ToString("R", CultureInfo.InvariantCulture)));
                    break;
            }

            row.Add(element);
        }

        return row;
    }

    /// <summary>Removes the characters XML 1.0 can't carry (most control characters, lone surrogates), so one odd value never makes the file unreadable.</summary>
    internal static string Sanitize(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], c))
            {
                result.Append(c).Append(text[++i]);
            }
            else if (XmlConvert.IsXmlChar(c))
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }

    internal static string ColumnName(int index)
    {
        var name = new StringBuilder();
        for (var n = index + 1; n > 0; n = (n - 1) / 26)
        {
            name.Insert(0, (char)('A' + ((n - 1) % 26)));
        }

        return name.ToString();
    }

    private static int ColumnIndex(string letters)
    {
        var column = 0;
        foreach (var ch in letters)
        {
            column = (column * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
        }

        return column - 1;
    }

    // Styles -----------------------------------------------------------------------------------------------------------

    private static void WriteStyles(XmlWriter w)
    {
        w.WriteStartElement("styleSheet", Main);
        w.WriteStartElement("numFmts");
        w.WriteAttributeString("count", "2");
        NumberFormat(w, 164, "yyyy\\-mm\\-dd");
        NumberFormat(w, 165, "yyyy\\-mm\\-dd\\ hh:mm:ss");
        w.WriteEndElement();
        w.WriteStartElement("fonts");
        w.WriteAttributeString("count", "2");
        Font(w, bold: false);
        Font(w, bold: true);
        w.WriteEndElement();
        w.WriteStartElement("fills");
        w.WriteAttributeString("count", "2");
        w.WriteRaw("<fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>");
        w.WriteEndElement();
        w.WriteStartElement("borders");
        w.WriteAttributeString("count", "1");
        w.WriteRaw("<border><left/><right/><top/><bottom/><diagonal/></border>");
        w.WriteEndElement();
        w.WriteStartElement("cellStyleXfs");
        w.WriteAttributeString("count", "1");
        w.WriteRaw("<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/>");
        w.WriteEndElement();
        w.WriteStartElement("cellXfs");
        w.WriteAttributeString("count", "4");
        w.WriteRaw("<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>");
        w.WriteRaw("<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>");
        w.WriteRaw("<xf numFmtId=\"165\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>");
        w.WriteRaw("<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>");
        w.WriteEndElement();
        w.WriteStartElement("cellStyles");
        w.WriteAttributeString("count", "1");
        w.WriteRaw("<cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/>");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void NumberFormat(XmlWriter w, int id, string code)
    {
        w.WriteStartElement("numFmt");
        w.WriteAttributeString("numFmtId", id.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("formatCode", code);
        w.WriteEndElement();
    }

    private static void Font(XmlWriter w, bool bold)
    {
        w.WriteStartElement("font");
        if (bold)
        {
            w.WriteStartElement("b");
            w.WriteEndElement();
        }

        w.WriteStartElement("sz");
        w.WriteAttributeString("val", "11");
        w.WriteEndElement();
        w.WriteStartElement("name");
        w.WriteAttributeString("val", "Calibri");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    /// <summary>Adds a date and a date-and-time cell format to an existing workbook's styles and returns their indexes.</summary>
    private static (int Date, int DateTime) AddDateStyles(ZipArchive zip, string stylesPath)
    {
        XDocument styles;
        using (var reader = ExcelWorkbook.Open(zip, stylesPath, ExcelWorkbook.MaxSmallPartBytes, required: true)!)
        {
            styles = XDocument.Load(reader);
        }

        var root = styles.Root ?? throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
        var ns = root.Name.Namespace;
        var cellXfs = root.Element(ns + "cellXfs") ?? throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
        var numFmts = root.Element(ns + "numFmts");
        if (numFmts is null)
        {
            numFmts = new XElement(ns + "numFmts", new XAttribute("count", 0));
            root.AddFirst(numFmts);
        }

        var nextId = Math.Max(164, numFmts.Elements(ns + "numFmt")
            .Select(f => int.TryParse((string?)f.Attribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id + 1 : 0).DefaultIfEmpty(0).Max());
        var dateFormat = nextId;
        var dateTimeFormat = nextId + 1;
        numFmts.Add(new XElement(ns + "numFmt", new XAttribute("numFmtId", dateFormat), new XAttribute("formatCode", "yyyy\\-mm\\-dd")));
        numFmts.Add(new XElement(ns + "numFmt", new XAttribute("numFmtId", dateTimeFormat), new XAttribute("formatCode", "yyyy\\-mm\\-dd\\ hh:mm:ss")));
        numFmts.SetAttributeValue("count", numFmts.Elements(ns + "numFmt").Count());

        // A format points at cell style 0 only when the stylesheet has one: a reference to a missing style makes Excel offer to repair the file.
        var hasCellStyle = root.Element(ns + "cellStyleXfs")?.Elements(ns + "xf").Any() == true;
        var first = cellXfs.Elements(ns + "xf").Count();
        foreach (var format in new[] { dateFormat, dateTimeFormat })
        {
            var xf = new XElement(ns + "xf", new XAttribute("numFmtId", format), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0));
            if (hasCellStyle)
            {
                xf.Add(new XAttribute("xfId", 0));
            }

            xf.Add(new XAttribute("applyNumberFormat", 1));
            cellXfs.Add(xf);
        }

        cellXfs.SetAttributeValue("count", first + 2);

        zip.GetEntry(stylesPath)!.Delete();
        var entry = zip.CreateEntry(stylesPath, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false });
        styles.Save(writer);
        return (first, first + 1);
    }

    // Package ----------------------------------------------------------------------------------------------------------

    private static void Entry(ZipArchive zip, string name, Action<XmlWriter> write)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false });
        writer.WriteStartDocument(standalone: true);
        write(writer);
        writer.WriteEndDocument();
    }

    private static void Default(XmlWriter w, string extension, string contentType)
    {
        w.WriteStartElement("Default");
        w.WriteAttributeString("Extension", extension);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void Override(XmlWriter w, string partName, string contentType)
    {
        w.WriteStartElement("Override");
        w.WriteAttributeString("PartName", partName);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void Relation(XmlWriter w, string id, string type, string target)
    {
        w.WriteStartElement("Relationship");
        w.WriteAttributeString("Id", id);
        w.WriteAttributeString("Type", type);
        w.WriteAttributeString("Target", target);
        w.WriteEndElement();
    }
}
