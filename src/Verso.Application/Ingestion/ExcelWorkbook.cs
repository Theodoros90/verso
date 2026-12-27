using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Verso.Application.Ingestion;

/// <summary>Why a workbook can't be read: a stable code and a message that never repeats a cell's value.</summary>
public sealed record WorkbookProblem(string Code, string Message);

/// <summary>
/// Reads the first visible sheet of an Excel workbook (.xlsx, Office Open XML) as CSV text (ADR 0063), so the Parse step reads a
/// workbook exactly as it reads a CSV file. Built on the BCL only (System.IO.Compression and XmlReader): no package, no formulas
/// calculated (the value Excel saved is used), no macros, DTDs refused. Every part is read through a size limit, so a small file that
/// unpacks into a huge one is refused rather than read.
/// <list type="bullet">
/// <item>Text as it is; numbers in plain invariant notation (at most 15 significant digits, as Excel shows them);
/// TRUE / FALSE; an error cell as its code, such as #N/A.</item>
/// <item>A number in a date or time format: <c>yyyy-mm-dd</c>, <c>yyyy-mm-ddTHH:mm:ss</c>, or <c>HH:mm:ss</c> for a time alone.</item>
/// <item>Empty rows are left out; every row has as many fields as the widest row; a field is quoted when it needs to be.</item>
/// </list>
/// The older binary .xls format and password-protected workbooks are not read.
/// </summary>
public static class ExcelWorkbook
{
    public const string Extension = ".xlsx";
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>One header row and at most this many rows of values: the Parse step's own CSV limit.</summary>
    public const int MaxRows = Executions.RecordParser.MaxCsvRows;
    public const int MaxColumns = 256;
    public const int MaxEntries = 10_000;
    public const long MaxPartBytes = 64L * 1024 * 1024;
    public const long MaxSmallPartBytes = 8L * 1024 * 1024;

    private static readonly System.Buffers.SearchValues<char> NeedsQuotes = System.Buffers.SearchValues.Create(",;\t|\"\r\n");
    private static readonly byte[] ZipHeader = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] CompoundFileHeader = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private const string RelationshipsNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>True when the bytes begin like a ZIP package. Says nothing about whether it is a workbook.</summary>
    public static bool LooksLikeZip(ReadOnlySpan<byte> content) => content.StartsWith(ZipHeader);

    /// <summary>The first visible sheet as CSV text (comma separated, CR LF between rows), or the reason there is none.</summary>
    public static (string? Csv, WorkbookProblem? Problem) ToCsv(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.AsSpan().StartsWith(CompoundFileHeader))
        {
            return (null, new("workbook.protected", "The file is an older Excel file (.xls) or a workbook protected with a password. Save it as an Excel workbook (.xlsx) without a password."));
        }

        if (!LooksLikeZip(content))
        {
            return (null, Unreadable);
        }

        try
        {
            using var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxEntries)
            {
                return (null, TooLarge("has too many parts"));
            }

            return Read(zip);
        }
        catch (WorkbookException ex)
        {
            return (null, ex.Problem);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException or FormatException or OverflowException or ArgumentException)
        {
            return (null, Unreadable);
        }
    }

    internal static readonly WorkbookProblem Unreadable = new("workbook.unreadable", "The file isn't an Excel workbook (.xlsx) that Verso can read.");

    internal static WorkbookProblem TooLarge(string what) => new("workbook.too_large", $"The workbook {what}.");

    private static (string? Csv, WorkbookProblem? Problem) Read(ZipArchive zip)
    {
        var workbookPath = OfficeDocument(zip) ?? "xl/workbook.xml";
        var relations = Relationships(zip, RelationshipsPathOf(workbookPath));
        var (sheetRelation, date1904) = FirstVisibleSheet(zip, workbookPath);
        if (sheetRelation is null || !relations.TryGetValue(sheetRelation, out var sheet))
        {
            return (null, new("workbook.empty", "The workbook has no sheet to read."));
        }

        var folder = workbookPath.Contains('/', StringComparison.Ordinal) ? workbookPath[..(workbookPath.LastIndexOf('/') + 1)] : "";
        var sheetPath = Resolve(folder, sheet.Target);
        var strings = relations.Values.FirstOrDefault(r => r.Type.EndsWith("/sharedStrings", StringComparison.Ordinal)) is { } s
            ? SharedStrings(zip, Resolve(folder, s.Target)) : [];
        var dateStyles = relations.Values.FirstOrDefault(r => r.Type.EndsWith("/styles", StringComparison.Ordinal)) is { } st
            ? DateStyles(zip, Resolve(folder, st.Target)) : [];

        var rows = Cells(zip, sheetPath, strings, dateStyles, date1904);
        if (rows.Count == 0)
        {
            return (null, new("workbook.empty", "The first sheet has no values."));
        }

        var width = rows.Max(r => r.Keys.Max()) + 1;
        var csv = new StringBuilder();
        foreach (var row in rows)
        {
            for (var c = 0; c < width; c++)
            {
                if (c > 0)
                {
                    csv.Append(',');
                }

                AppendField(csv, row.GetValueOrDefault(c, ""));
            }

            csv.Append("\r\n");
        }

        return (csv.ToString(), null);
    }

    /// <summary>Quoted when it holds a separator the Parse step might detect, a quote or a line break, starts or ends with a space, or starts like JSON or XML.</summary>
    private static void AppendField(StringBuilder csv, string value)
    {
        var quote = value.Length > 0
            && (value.AsSpan().IndexOfAny(NeedsQuotes) >= 0 || value[0] is ' ' or '{' or '[' or '<' or '\uFEFF' || value[^1] == ' ');
        if (!quote)
        {
            csv.Append(value);
            return;
        }

        csv.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
    }

    // Package parts ----------------------------------------------------------------------------------------------------

    /// <summary>Where the first visible sheet and the styles of a workbook are (part names inside the package).</summary>
    internal sealed record SheetLocation(string SheetPath, string? StylesPath);

    /// <summary>The first visible sheet's part and the styles part, or null when the package has no sheet to use (ADR 0065 writes into it).</summary>
    internal static SheetLocation? Locate(ZipArchive zip)
    {
        var workbookPath = OfficeDocument(zip) ?? "xl/workbook.xml";
        var relations = Relationships(zip, RelationshipsPathOf(workbookPath));
        var (sheetRelation, _) = FirstVisibleSheet(zip, workbookPath);
        if (sheetRelation is null || !relations.TryGetValue(sheetRelation, out var sheet))
        {
            return null;
        }

        var folder = workbookPath.Contains('/', StringComparison.Ordinal) ? workbookPath[..(workbookPath.LastIndexOf('/') + 1)] : "";
        var styles = relations.Values.FirstOrDefault(r => r.Type.EndsWith("/styles", StringComparison.Ordinal)) is { } st ? Resolve(folder, st.Target) : null;
        return new SheetLocation(Resolve(folder, sheet.Target), styles);
    }

    internal sealed record Relationship(string Type, string Target);

    private static string? OfficeDocument(ZipArchive zip) =>
        Relationships(zip, "_rels/.rels").Values.FirstOrDefault(r => r.Type.EndsWith("/officeDocument", StringComparison.Ordinal)) is { } r
            ? Resolve("", r.Target) : null;

    internal static string RelationshipsPathOf(string part)
    {
        var slash = part.LastIndexOf('/');
        return slash < 0 ? "_rels/" + part + ".rels" : part[..(slash + 1)] + "_rels/" + part[(slash + 1)..] + ".rels";
    }

    /// <summary>A relationship target as a part name: absolute ("/xl/…") or relative to <paramref name="folder"/>, with "../" resolved.</summary>
    internal static string Resolve(string folder, string target)
    {
        var path = target.StartsWith('/') ? target[1..] : folder + target;
        var parts = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (segment is not ("." or ""))
            {
                parts.Add(segment);
            }
        }

        return string.Join('/', parts);
    }

    internal static Dictionary<string, Relationship> Relationships(ZipArchive zip, string path)
    {
        var result = new Dictionary<string, Relationship>(StringComparer.Ordinal);
        using var reader = Open(zip, path, MaxSmallPartBytes, required: false);
        if (reader is null)
        {
            return result;
        }

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship" && reader.NamespaceURI == RelationshipsNs
                && reader.GetAttribute("Id") is { } id && reader.GetAttribute("Target") is { } target
                && !string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
            {
                result[id] = new Relationship(reader.GetAttribute("Type") ?? "", target);
            }
        }

        return result;
    }

    /// <summary>The relationship id of the first sheet that isn't hidden, and whether dates count from 1904.</summary>
    internal static (string? Relation, bool Date1904) FirstVisibleSheet(ZipArchive zip, string workbookPath)
    {
        using var reader = Open(zip, workbookPath, MaxSmallPartBytes, required: true)!;
        var date1904 = false;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.LocalName == "workbookPr")
            {
                date1904 = reader.GetAttribute("date1904") is "1" or "true";
            }
            else if (reader.LocalName == "sheet" && reader.GetAttribute("state") is not ("hidden" or "veryHidden"))
            {
                return (RelationshipId(reader), date1904);
            }
        }

        return (null, date1904);
    }

    /// <summary>The r:id attribute, whatever prefix the relationships namespace has (transitional or strict).</summary>
    private static string? RelationshipId(XmlReader reader)
    {
        for (var i = 0; i < reader.AttributeCount; i++)
        {
            reader.MoveToAttribute(i);
            if (reader.LocalName == "id" && reader.NamespaceURI.Length > 0)
            {
                var value = reader.Value;
                reader.MoveToElement();
                return value;
            }
        }

        reader.MoveToElement();
        return null;
    }

    private static List<string> SharedStrings(ZipArchive zip, string path)
    {
        var result = new List<string>();
        using var reader = Open(zip, path, MaxPartBytes, required: false);
        if (reader is null)
        {
            return result;
        }

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
            {
                result.Add(StringItem(reader));
            }
        }

        return result;
    }

    /// <summary>The text of an &lt;si&gt; or &lt;is&gt; element: every &lt;t&gt; in it, rich-text runs joined, phonetic hints (&lt;rPh&gt;) left out.</summary>
    private static string StringItem(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            return "";
        }

        var text = new StringBuilder();
        var depth = reader.Depth;
        var phonetic = -1;
        var more = reader.Read();
        while (more && reader.Depth > depth)
        {
            if (phonetic < 0 && reader.NodeType == XmlNodeType.Element && reader.LocalName == "t" && !reader.IsEmptyElement)
            {
                // reads past </t>: the reader already stands on the next node
                text.Append(reader.ReadElementContentAsString());
                more = !reader.EOF;
                continue;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "rPh" && !reader.IsEmptyElement)
            {
                phonetic = reader.Depth;
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == phonetic)
            {
                phonetic = -1;
            }

            more = reader.Read();
        }

        return text.ToString();
    }

    /// <summary>The indexes of the cell formats (cellXfs) whose number format shows a date or a time.</summary>
    private static HashSet<int> DateStyles(ZipArchive zip, string path)
    {
        var result = new HashSet<int>();
        using var reader = Open(zip, path, MaxSmallPartBytes, required: false);
        if (reader is null)
        {
            return result;
        }

        var custom = new Dictionary<int, bool>();
        var inCellFormats = false;
        var index = 0;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "numFmt"
                && int.TryParse(reader.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                custom[id] = IsDateFormat(reader.GetAttribute("formatCode") ?? "");
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "cellXfs")
            {
                inCellFormats = !reader.IsEmptyElement;
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "cellXfs")
            {
                inCellFormats = false;
            }
            else if (inCellFormats && reader.NodeType == XmlNodeType.Element && reader.LocalName == "xf")
            {
                var format = int.TryParse(reader.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var f) ? f : 0;
                if (custom.TryGetValue(format, out var isDate) ? isDate : IsBuiltInDate(format))
                {
                    result.Add(index);
                }

                index++;
            }
        }

        return result;
    }

    /// <summary>Excel's built-in date and time formats (14–22, 45–47) and the East Asian ones (27–36, 50–58).</summary>
    internal static bool IsBuiltInDate(int id) => id is (>= 14 and <= 22) or (>= 27 and <= 36) or (>= 45 and <= 47) or (>= 50 and <= 58);

    /// <summary>
    /// A custom format shows a date or time when, outside quoted text, escaped characters and [colour] / [condition] / [$-locale]
    /// sections, it uses d, m, y, h or s. Only the first section (positive numbers) counts. Elapsed times such as [h]:mm count.
    /// </summary>
    internal static bool IsDateFormat(string code)
    {
        var quoted = false;
        for (var i = 0; i < code.Length; i++)
        {
            var ch = code[i];
            if (quoted)
            {
                quoted = ch != '"';
                continue;
            }

            switch (ch)
            {
                case '"':
                    quoted = true;
                    break;
                case '\\' or '_' or '*':
                    i++; // the next character is shown as it is (or is padding)
                    break;
                case ';':
                    return false;
                case '[':
                    var end = code.IndexOf(']', i);
                    if (end < 0)
                    {
                        return false;
                    }

                    var inside = code[(i + 1)..end].ToLowerInvariant();
                    if (inside.Length > 0 && inside.All(c => c is 'h' or 'm' or 's'))
                    {
                        return true;
                    }

                    i = end;
                    break;
                default:
                    if (char.ToLowerInvariant(ch) is 'd' or 'm' or 'y' or 'h' or 's')
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    // Sheet ------------------------------------------------------------------------------------------------------------

    /// <summary>The rows that hold at least one value, in order, each a map of column index (0-based) to text.</summary>
    private static List<Dictionary<int, string>> Cells(ZipArchive zip, string path, List<string> strings, HashSet<int> dateStyles, bool date1904)
    {
        var rows = new List<Dictionary<int, string>>();
        using var reader = Open(zip, path, MaxPartBytes, required: true)!;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row")
            {
                continue;
            }

            if (reader.IsEmptyElement)
            {
                continue;
            }

            var row = new Dictionary<int, string>();
            var rowDepth = reader.Depth;
            var column = -1;
            while (reader.Read() && reader.Depth > rowDepth)
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c")
                {
                    continue;
                }

                column = ColumnIndex(reader.GetAttribute("r")) is { } c && c > column ? c : column + 1;
                if (column >= MaxColumns)
                {
                    throw new WorkbookException(TooLarge($"uses more than {MaxColumns} columns"));
                }

                var value = CellValue(reader, strings, dateStyles, date1904);
                if (value.Length > 0)
                {
                    row[column] = value;
                }
            }

            if (row.Count > 0)
            {
                if (rows.Count > MaxRows)
                {
                    throw new WorkbookException(TooLarge(string.Create(CultureInfo.InvariantCulture, $"has more than {MaxRows:N0} rows below its header")));
                }

                rows.Add(row);
            }
        }

        return rows;
    }

    private static string CellValue(XmlReader reader, List<string> strings, HashSet<int> dateStyles, bool date1904)
    {
        var type = reader.GetAttribute("t") ?? "n";
        var style = int.TryParse(reader.GetAttribute("s"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;
        if (reader.IsEmptyElement)
        {
            return "";
        }

        string? raw = null;
        string? inline = null;
        var depth = reader.Depth;
        var more = reader.Read();
        while (more && reader.Depth > depth)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "v" && !reader.IsEmptyElement)
            {
                // reads past </v>: the reader already stands on the next node
                raw = reader.ReadElementContentAsString();
                more = !reader.EOF;
                continue;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "is")
            {
                inline = StringItem(reader); // ends on </is>
            }

            more = reader.Read();
        }

        return type switch
        {
            "s" => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < strings.Count
                ? strings[i] : throw new WorkbookException(Unreadable),
            "inlineStr" => inline ?? "",
            "str" or "e" => raw ?? "",
            "b" => raw switch { "1" => "TRUE", "0" => "FALSE", _ => raw ?? "" },
            "d" => raw ?? "", // an ISO date stored as text (strict files)
            _ => raw is null ? "" : Number(raw, dateStyles.Contains(style), date1904),
        };
    }

    private static string Number(string raw, bool date, bool date1904)
    {
        var value = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (date && value >= 0 && value < 2_958_466) // up to 9999-12-31
        {
            var seconds = (long)Math.Round(value * 86_400, MidpointRounding.AwayFromZero);
            // The 1900 system counts a 29 February 1900 that never was (serial 60), so serials before it start a day later.
            var start = date1904 ? new DateTime(1904, 1, 1) : value is >= 1 and < 61 ? new DateTime(1899, 12, 31) : new DateTime(1899, 12, 30);
            var moment = start.AddSeconds(seconds);
            if (value < 1 && !date1904)
            {
                return moment.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            }

            return seconds % 86_400 == 0
                ? moment.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : moment.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }

        // As Excel shows a number: 15 significant digits, so 0.1 + 0.2 reads 0.3; a whole number has no decimal point.
        var text = value.ToString("G15", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    /// <summary>The 0-based column of a reference such as "B12" (A = 0, Z = 25, AA = 26).</summary>
    private static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference))
        {
            return null;
        }

        var column = 0;
        var letters = 0;
        foreach (var ch in reference)
        {
            if (!char.IsAsciiLetter(ch))
            {
                break;
            }

            column = (column * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
            if (++letters > 3)
            {
                return null;
            }
        }

        return letters == 0 ? null : column - 1;
    }

    // Reading ----------------------------------------------------------------------------------------------------------

    internal static XmlReader? Open(ZipArchive zip, string path, long limit, bool required)
    {
        var entry = zip.GetEntry(path);
        if (entry is null)
        {
            return required ? throw new WorkbookException(Unreadable) : null;
        }

        if (entry.Length > limit)
        {
            throw new WorkbookException(TooLarge("is too large to read"));
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CloseInput = true,
            MaxCharactersInDocument = limit,
        };
        return XmlReader.Create(new LimitedStream(entry.Open(), limit), settings);
    }

    internal sealed class WorkbookException(WorkbookProblem problem) : Exception(problem.Message)
    {
        public WorkbookProblem Problem { get; } = problem;
    }

    /// <summary>Stops reading past <paramref name="limit"/> bytes, whatever size the ZIP directory claims.</summary>
    private sealed class LimitedStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            _read += n;
            return _read > limit ? throw new WorkbookException(TooLarge("is too large to read")) : n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
