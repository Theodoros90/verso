using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Verso.Application.Ingestion;

/// <summary>
/// The parts of an Excel template (ADR 0078), read whole into memory through size limits, with only known kinds of content let in: no macros, no links to
/// other files, no data connections, no embedded objects. The file is untrusted until <see cref="Read"/> has accepted it.
/// </summary>
internal sealed class ExcelTemplatePackage
{
    public const int MaxParts = 1_000;

    /// <summary>All parts together, unpacked: the uploaded file is at most 1 MB, so this is already 16:1.</summary>
    public const long MaxUnpackedBytes = 16L * 1024 * 1024;

    private const string ContentTypesPart = "[Content_Types].xml";
    private const string Sml = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
    private const string Dml = "application/vnd.openxmlformats-officedocument.";

    public const string WorkbookType = Sml + "sheet.main+xml";
    public const string WorksheetType = Sml + "worksheet+xml";
    public const string TableType = Sml + "table+xml";
    public const string CommentsType = Sml + "comments+xml";
    public const string ChartType = Dml + "drawingml.chart+xml";
    public const string DrawingType = Dml + "drawing+xml";
    private const string VmlType = Dml + "vmlDrawing";
    private const string RelationshipsType = "application/vnd.openxmlformats-package.relationships+xml";

    public static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    public static readonly XNamespace ContentNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    public static readonly XNamespace OfficeRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static readonly HashSet<string> Kept = new(StringComparer.OrdinalIgnoreCase)
    {
        WorkbookType, WorksheetType, TableType, CommentsType, ChartType, DrawingType, VmlType, RelationshipsType,
        Sml + "chartsheet+xml", Sml + "styles+xml", Sml + "sharedStrings+xml", Sml + "sheetMetadata+xml",
        Dml + "theme+xml", Dml + "themeOverride+xml", Dml + "drawingml.chartshapes+xml",
        "application/vnd.ms-office.chartstyle+xml", "application/vnd.ms-office.chartcolorstyle+xml",
        "image/png", "image/jpeg", "image/jpg", "image/gif", "image/svg+xml",
    };

    /// <summary>
    /// Accepted but never passed on: the names of people, companies and printers, sensitivity labels, SharePoint's own data, and the order Excel last
    /// calculated in. Excel opens a workbook without them.
    /// </summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        Sml + "calcChain+xml", Sml + "printerSettings",
        "application/vnd.openxmlformats-package.core-properties+xml", Dml + "extended-properties+xml", Dml + "custom-properties+xml",
        Dml + "customXmlProperties+xml", "application/vnd.ms-office.classificationlabels+xml",
    };

    /// <summary>File properties with the preview picture, sensitivity labels, SharePoint's data.</summary>
    private static readonly string[] DroppedFolders = ["docProps/", "docMetadata/", "customXml/"];

    private static readonly (string Part, string Name)[] Refused =
    [
        ("vbaProject", "macros"), ("macroEnabled", "macros (save it as .xlsx)"), ("macrosheet", "macros"), ("intlmacrosheet", "macros"), ("template.main", "the Excel template format (save it as .xlsx)"),
        ("activeX", "ActiveX controls"), ("controlproperties", "form controls"), ("oleObject", "embedded files"), ("externalLink", "links to other workbooks"),
        ("connections", "data connections"), ("queryTable", "queries"), ("model", "a data model"), ("pivot", "pivot tables"), ("slicer", "slicers"), ("timeline", "timelines"),
        ("threadedcomments", "comment threads (use notes instead)"), ("person", "comment threads (use notes instead)"), ("chartex", "a newer chart type, such as a waterfall or treemap chart"),
        ("rdrich", "pictures or data types inside cells"), ("rdarray", "pictures or data types inside cells"), ("dialogsheet", "a dialog sheet"), ("xmlMaps", "XML maps"),
    ];

    private readonly Dictionary<string, byte[]> _parts;
    private readonly Dictionary<string, string> _types;
    private readonly Dictionary<string, XDocument> _documents = new(StringComparer.OrdinalIgnoreCase);

    private ExcelTemplatePackage(Dictionary<string, byte[]> parts, Dictionary<string, string> types)
    {
        _parts = parts;
        _types = types;
    }

    /// <summary>The package, or why it isn't accepted. A file that can't be read at all throws <see cref="ExcelWorkbook.WorkbookException"/>.</summary>
    public static (ExcelTemplatePackage Package, IReadOnlyList<string> Problems) Read(byte[] content)
    {
        var parts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using (var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read))
        {
            if (zip.Entries.Count > MaxParts)
            {
                throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.TooLarge("has too many parts"));
            }

            long total = 0;
            var buffer = new byte[81_920];
            foreach (var entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                using var stream = entry.Open();
                using var memory = new MemoryStream();
                int n;
                while ((n = stream.Read(buffer)) > 0)
                {
                    // Counted while reading, whatever size the ZIP directory claims.
                    if ((total += n) > MaxUnpackedBytes)
                    {
                        throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.TooLarge("is too large once unpacked"));
                    }

                    memory.Write(buffer, 0, n);
                }

                if (!parts.TryAdd(entry.FullName.Replace('\\', '/').TrimStart('/'), memory.ToArray()))
                {
                    throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable); // two parts of one name: programs would disagree on which one counts
                }
            }
        }

        if (!parts.TryGetValue(ContentTypesPart, out var typesPart))
        {
            throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
        }

        var typesDocument = Parse(typesPart);
        var defaults = Unique(typesDocument.Root!.Elements(ContentNs + "Default"), "Extension");
        var overrides = Unique(typesDocument.Root!.Elements(ContentNs + "Override"), "PartName");
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var name in parts.Keys.Where(n => n != ContentTypesPart).ToList())
        {
            var type = overrides.GetValueOrDefault(name) ?? defaults.GetValueOrDefault(name[(name.LastIndexOf('.') + 1)..]) ?? "";
            if (DroppedFolders.Any(f => name.StartsWith(f, StringComparison.OrdinalIgnoreCase)) || Dropped.Contains(type))
            {
                parts.Remove(name);
            }
            else if (Kept.Contains(type))
            {
                types[name] = type;
            }
            else
            {
                var known = Refused.FirstOrDefault(r => type.Contains(r.Part, StringComparison.OrdinalIgnoreCase)).Name;
                problems.Add($"The workbook contains {known ?? $"a kind of content Verso doesn't accept ({Short(name)})"}.");
            }
        }

        var package = new ExcelTemplatePackage(parts, types);
        problems.AddRange(package.CheckLinks());
        return (package, [.. problems.Distinct()]);

        static Dictionary<string, string> Unique(IEnumerable<XElement> elements, string name)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in elements)
            {
                if (!result.TryAdd(((string?)e.Attribute(name) ?? "").TrimStart('/'), (string?)e.Attribute("ContentType") ?? ""))
                {
                    throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
                }
            }

            return result;
        }
    }

    /// <summary>Only a web or email link the designer typed may point outside the file; form controls hide in the drawings Excel keeps for notes.</summary>
    private IEnumerable<string> CheckLinks()
    {
        foreach (var name in _types.Where(t => t.Value == RelationshipsType).Select(t => t.Key))
        {
            foreach (var external in Document(name).Root!.Elements(RelNs + "Relationship").Where(IsExternal))
            {
                var link = ((string?)external.Attribute("Type") ?? "").EndsWith("/hyperlink", StringComparison.Ordinal);
                if (!link || !Uri.TryCreate((string?)external.Attribute("Target"), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
                {
                    yield return "The workbook links to something outside the file. Only web (http, https) and email links are accepted.";
                }
            }
        }

        foreach (var name in PartsOf(VmlType))
        {
            if (Document(name).Descendants().Any(e => e.Name.LocalName == "ClientData" && (string?)e.Attribute("ObjectType") != "Note"))
            {
                yield return "The workbook contains form controls.";
            }
        }
    }

    public IEnumerable<string> PartsOf(string contentType) =>
        _types.Where(t => string.Equals(t.Value, contentType, StringComparison.OrdinalIgnoreCase)).Select(t => t.Key).OrderBy(n => n, StringComparer.Ordinal);

    public bool IsType(string name, string contentType) => _types.TryGetValue(name, out var type) && string.Equals(type, contentType, StringComparison.OrdinalIgnoreCase);

    public bool Has(string name) => _parts.ContainsKey(name);

    /// <summary>A part as XML, parsed once; changes to it are written by <see cref="Write"/>.</summary>
    public XDocument Document(string name)
    {
        if (!_documents.TryGetValue(name, out var document))
        {
            document = _parts.TryGetValue(name, out var bytes) ? Parse(bytes) : throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable);
            _documents[name] = document;
        }

        return document;
    }

    /// <summary>The parts this part points at inside the file: the relationship's id, type and part name.</summary>
    public IReadOnlyList<(string Id, string Type, string Part)> Relations(string part)
    {
        var rels = ExcelWorkbook.RelationshipsPathOf(part);
        if (!Has(rels))
        {
            return [];
        }

        var folder = part.Contains('/', StringComparison.Ordinal) ? part[..(part.LastIndexOf('/') + 1)] : "";
        return [.. Document(rels).Root!.Elements(RelNs + "Relationship").Where(r => !IsExternal(r))
            .Select(r => ((string?)r.Attribute("Id") ?? "", (string?)r.Attribute("Type") ?? "", ExcelWorkbook.Resolve(folder, (string?)r.Attribute("Target") ?? "")))];
    }

    /// <summary>The workbook with its changed parts. <paramref name="streamed"/> writes a part itself (a sheet with many rows is never held whole).</summary>
    public byte[] Write(IReadOnlyDictionary<string, Action<XmlWriter>> streamed, long maxBytes)
    {
        DropLinksToMissingParts();
        var types = new XDocument(new XElement(ContentNs + "Types",
            new XElement(ContentNs + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", RelationshipsType)),
            new XElement(ContentNs + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            _types.Where(t => t.Value != RelationshipsType).OrderBy(t => t.Key, StringComparer.Ordinal)
                .Select(t => new XElement(ContentNs + "Override", new XAttribute("PartName", "/" + t.Key), new XAttribute("ContentType", t.Value)))));

        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            Xml(zip, ContentTypesPart, types.Save);
            foreach (var name in _types.Keys.OrderBy(n => n, StringComparer.Ordinal))
            {
                if (streamed.TryGetValue(name, out var write))
                {
                    Xml(zip, name, write);
                }
                else if (_documents.TryGetValue(name, out var document))
                {
                    Xml(zip, name, document.Save);
                }
                else
                {
                    using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                    stream.Write(_parts[name]);
                }

                if (memory.Length > maxBytes)
                {
                    break; // the caller refuses it
                }
            }
        }

        return memory.ToArray();
    }

    /// <summary>Takes out the relationships to parts that are not passed on, and the attributes that name them.</summary>
    private void DropLinksToMissingParts()
    {
        foreach (var rels in _types.Where(t => t.Value == RelationshipsType).Select(t => t.Key).ToList())
        {
            var slash = rels.LastIndexOf("_rels/", StringComparison.OrdinalIgnoreCase);
            var folder = rels[..slash];
            var owner = folder + rels[(slash + "_rels/".Length)..^".rels".Length];
            var gone = Document(rels).Root!.Elements(RelNs + "Relationship")
                .Where(r => !IsExternal(r) && !Has(ExcelWorkbook.Resolve(folder, (string?)r.Attribute("Target") ?? ""))).ToList();
            if (gone.Count == 0)
            {
                continue;
            }

            var ids = gone.Select(r => (string?)r.Attribute("Id")).ToHashSet();
            gone.Remove();
            if (Has(owner)) // the printer settings of a sheet's <pageSetup r:id="…">
            {
                Document(owner).Descendants().Attributes(OfficeRel + "id").Where(a => ids.Contains(a.Value)).ToList().ForEach(a => a.Remove());
            }
        }
    }

    private static bool IsExternal(XElement relationship) => string.Equals((string?)relationship.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);

    private static XDocument Parse(byte[] bytes)
    {
        using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxUnpackedBytes,
        });
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        return document.Root is null ? throw new ExcelWorkbook.WorkbookException(ExcelWorkbook.Unreadable) : document;
    }

    private static void Xml(ZipArchive zip, string name, Action<XmlWriter> write)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false, NewLineHandling = NewLineHandling.None });
        write(writer);
    }

    private static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;
}
