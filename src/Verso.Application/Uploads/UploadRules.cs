using System.Text.Json;
using System.Text.Unicode;
using Verso.Application.Documents;

namespace Verso.Application.Uploads;

/// <summary>One accepted kind of uploaded file. The extension has a leading dot; the content type is what Verso records, never the client's.</summary>
public sealed record UploadType(string Extension, string ContentType, bool IsText);

/// <summary>Why an uploaded file was refused: a stable code and a message for the operator.</summary>
public sealed record UploadProblem(string Code, string Message);

/// <summary>
/// What the File upload step accepts (ADR 0023): a fixed list of types, checked by file name extension and by the first bytes of the content.
/// The content type the browser sends is never trusted.
/// </summary>
public static class UploadRules
{
    /// <summary>The largest upload the server takes, 25 MB. A step's "Largest file" can only be lower.</summary>
    public const long DefaultCeilingBytes = 26_214_400;

    /// <summary>A TIFF's canonical extension; <c>.tiff</c> counts as TIFF too.</summary>
    public const string TiffExtension = ".tif";

    private static readonly byte[] PdfHeader = "%PDF-"u8.ToArray();
    private static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpgHeader = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] TiffLittleHeader = [0x49, 0x49, 0x2A, 0x00];
    private static readonly byte[] TiffBigHeader = [0x4D, 0x4D, 0x00, 0x2A];
    private static readonly byte[] CompoundFileHeader = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static IReadOnlyDictionary<string, UploadType> Types { get; } = new Dictionary<string, UploadType>(StringComparer.Ordinal)
    {
        ["PDF"] = new(".pdf", "application/pdf", false),
        ["XML"] = new(".xml", "application/xml", true),
        ["CSV"] = new(".csv", "text/csv", true),
        ["JSON"] = new(".json", "application/json", true),
        ["TXT"] = new(".txt", "text/plain", true),
        // ADR 0069: a flat file from a legacy or banking system, such as a fixed-width file; it may be in a single-byte code page.
        ["DAT"] = new(".dat", "text/plain", true),
        // ADR 0100: an EDIFACT file for a Parse step, in the character set it states.
        ["EDI"] = new(".edi", "text/plain", true),
        ["PNG"] = new(".png", "image/png", false),
        ["JPG"] = new(".jpg", "image/jpeg", false),
        // ADR 0068 addendum 1: a scanned TIFF (one page or several) for Extract fields and Classify document, read through OCR.
        ["TIFF"] = new(TiffExtension, "image/tiff", false),
        // ADR 0063: checked by reading it as a workbook; the run gets its first sheet as CSV text.
        ["XLSX"] = new(Ingestion.ExcelWorkbook.Extension, Ingestion.ExcelWorkbook.ContentType, false),
        // ADR 0072: a container, never a run's file: File upload and Email inbox unpack it, and each file inside is checked against the other listed types.
        [ZipType] = new(Ingestion.ZipPackage.Extension, Ingestion.ZipPackage.ContentType, false),
        // ADR 0072 addendum 1: 7z and RAR archives, unpacked like a ZIP through the IArchiveReader (SharpCompress).
        [SevenZipType] = new(Ingestion.ArchiveFormats.SevenZipExtension, Ingestion.ArchiveFormats.SevenZipContentType, false),
        [RarType] = new(Ingestion.ArchiveFormats.RarExtension, Ingestion.ArchiveFormats.RarContentType, false),
    };

    /// <summary>The ZIP type's name in "Accepted file types" (ADR 0072).</summary>
    public const string ZipType = "ZIP";

    /// <summary>The 7z type's name in "Accepted file types" (ADR 0072 addendum 1).</summary>
    public const string SevenZipType = "7Z";

    /// <summary>The RAR type's name in "Accepted file types" (ADR 0072 addendum 1).</summary>
    public const string RarType = "RAR";

    /// <summary>The accepted types without the archive types: what the files inside an archive may be (ADR 0072).</summary>
    public static IReadOnlyList<UploadType> InsideZip(IReadOnlyList<UploadType> accepted) =>
        [.. (accepted ?? []).Where(t => !Ingestion.ArchiveFormats.IsArchiveName("x" + t.Extension))];

    /// <summary>True when the accepted types include ZIP.</summary>
    public static bool AcceptsZip(IReadOnlyList<UploadType> accepted) => AcceptsArchive(accepted, Ingestion.ArchiveFormat.Zip);

    /// <summary>True when the accepted types include the archive format (ADR 0072 and addendum 1).</summary>
    public static bool AcceptsArchive(IReadOnlyList<UploadType> accepted, Ingestion.ArchiveFormat format) =>
        (accepted ?? []).Any(t => t.Extension == Ingestion.ArchiveFormats.Extension(format));

    private static readonly Dictionary<string, long> Sizes = new(StringComparer.Ordinal)
    {
        ["1mb"] = 1_048_576,
        ["10mb"] = 10_485_760,
        ["25mb"] = 26_214_400,
    };

    private static List<string> Tokens(string accept) =>
        [.. accept.Split(',').Select(t => t.Trim().ToUpperInvariant())];

    /// <summary>Design-time check of the step's "Accepted file types": a comma-separated list of known types, at least one, none twice. Null when fine.</summary>
    public static string? ValidateAccept(string? accept)
    {
        if (string.IsNullOrWhiteSpace(accept))
        {
            return "Choose at least one accepted file type.";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in Tokens(accept))
        {
            if (token.Length == 0)
            {
                return "The accepted file types have an empty entry. Separate the types with single commas.";
            }

            if (!Types.ContainsKey(token))
            {
                return $"'{token}' is not an accepted file type. Choose from {string.Join(", ", Types.Keys)}.";
            }

            if (!seen.Add(token))
            {
                return $"'{token}' is listed more than once.";
            }
        }

        if (seen.All(t => t is ZipType or SevenZipType or RarType))
        {
            var archives = string.Join(", ", seen);
            return seen.Count == 1
                ? $"{archives} needs the types allowed inside it too, such as {archives}, PDF."
                : $"{archives} need the types allowed inside them too, such as {archives}, PDF.";
        }

        return null;
    }

    /// <summary>The types named by an already validated list. Unknown names are skipped.</summary>
    public static IReadOnlyList<UploadType> ParseAccept(string accept) =>
        [.. Tokens(accept).Distinct(StringComparer.Ordinal).Where(Types.ContainsKey).Select(t => Types[t])];

    /// <summary>The byte limit for a "Largest file" choice, never above <paramref name="ceiling"/>. An unknown choice (including the old <c>100mb</c>) gets the ceiling.</summary>
    public static long MaxBytes(string maxSizeKey, long ceiling) =>
        Sizes.TryGetValue(maxSizeKey ?? "", out var bytes) ? Math.Min(bytes, ceiling) : ceiling;

    /// <summary>Checks a file against the accepted types: not empty, its extension is accepted, and the content looks like what the extension says. Null when fine.</summary>
    public static UploadProblem? Check(string fileName, ReadOnlySpan<byte> content, IReadOnlyList<UploadType> accepted)
    {
        if (content.Length == 0)
        {
            return new("upload.empty", "The file is empty.");
        }

        var type = Match(fileName, accepted);
        if (type is null)
        {
            return new("upload.type_not_allowed", "This kind of file is not accepted here.");
        }

        if (type.Extension == Ingestion.ExcelWorkbook.Extension)
        {
            if (!Ingestion.ExcelWorkbook.LooksLikeZip(content) && !content.StartsWith(CompoundFileHeader))
            {
                return new("upload.content_mismatch", "The content of the file does not match its file name extension.");
            }

            // Reading it is the check: a workbook Verso can't read is refused here, not later in the run.
            var (_, problem) = Ingestion.ExcelWorkbook.ToCsv(content.ToArray());
            return problem is null ? null : new("upload." + problem.Code.Replace("workbook.", "workbook_", StringComparison.Ordinal), problem.Message);
        }

        if (Ingestion.ArchiveFormats.Of("x" + type.Extension) is { } archive)
        {
            // Only the start is checked here; the files inside are read and checked when it is unpacked.
            return archive == Ingestion.ArchiveFormat.Zip && Ingestion.ZipPackage.IsEmptyZip(content) ? new("upload.empty", "The ZIP holds no files.")
                : Ingestion.ArchiveFormats.LooksLike(archive, content) ? null
                : new("upload.content_mismatch", "The content of the file does not match its file name extension.");
        }

        var ok = type.Extension switch
        {
            ".pdf" => content.StartsWith(PdfHeader),
            ".png" => content.StartsWith(PngHeader),
            ".jpg" => content.StartsWith(JpgHeader),
            TiffExtension => content.StartsWith(TiffLittleHeader) || content.StartsWith(TiffBigHeader),
            ".txt" or ".dat" => IsFlatText(content),
            ".edi" => IsFlatText(content) && IsEdifact(content),
            _ => IsPlainText(content, type.Extension == ".json"),
        };
        return ok ? null : new("upload.content_mismatch", "The content of the file does not match its file name extension.");
    }

    /// <summary>The accepted type a file name's extension names (case-insensitive; <c>.jpeg</c> counts as JPG, <c>.tiff</c> as TIFF), or null.</summary>
    public static UploadType? Match(string fileName, IReadOnlyList<UploadType> accepted)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        var dot = (fileName ?? "").LastIndexOf('.');
        var extension = dot >= 0 ? fileName![dot..] : "";
        return accepted.FirstOrDefault(t => string.Equals(t.Extension, extension, StringComparison.OrdinalIgnoreCase)
            // .jpeg is the same format as .jpg
            || (t.Extension == ".jpg" && string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
            // .tiff is the same format as .tif
            || (t.Extension == TiffExtension && string.Equals(extension, ".tiff", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Valid UTF-8 without NUL bytes and not another known kind of file; for JSON also exactly one strict JSON value (no comments,
    /// no trailing commas), after an optional UTF-8 byte-order mark. Works on the bytes only: no string is built, so a 25 MB file
    /// is checked without copying it.
    /// </summary>
    private static bool IsPlainText(ReadOnlySpan<byte> content, bool json)
    {
        // a file of another known kind hiding behind a text extension
        if (content.Contains((byte)0) || content.StartsWith(PdfHeader) || content.StartsWith(PngHeader) || content.StartsWith(JpgHeader))
        {
            return false;
        }

        if (!Utf8.IsValid(content))
        {
            return false;
        }

        return !json || IsSingleJsonValue(content.StartsWith(Utf8Bom) ? content[Utf8Bom.Length..] : content);
    }

    /// <summary>
    /// A .txt or .dat file (ADR 0069): text in any code page, so it need not be UTF-8, but no NUL byte and not another known kind of file.
    /// </summary>
    private static bool IsFlatText(ReadOnlySpan<byte> content) =>
        !content.Contains((byte)0) && !content.StartsWith(PdfHeader) && !content.StartsWith(PngHeader) && !content.StartsWith(JpgHeader)
        && !content.StartsWith(TiffLittleHeader) && !content.StartsWith(TiffBigHeader) && !content.StartsWith(CompoundFileHeader)
        && !Ingestion.ExcelWorkbook.LooksLikeZip(content);

    /// <summary>An .edi file starts with UNA or UNB, after blank space at most (ADR 0100).</summary>
    private static bool IsEdifact(ReadOnlySpan<byte> content)
    {
        var start = (content.StartsWith(Utf8Bom) ? content[Utf8Bom.Length..] : content).TrimStart(" \t\r\n"u8);
        return start.StartsWith("UNA"u8) || start.StartsWith("UNB"u8);
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static bool IsSingleJsonValue(ReadOnlySpan<byte> utf8)
    {
        // The defaults of JsonDocument.Parse: comments and trailing commas refused, one value only, depth 64.
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        try
        {
            while (reader.Read())
            {
                // only the structure is checked; the UTF-8 of the whole file was checked before
            }

            // Read() returned false: the whole input was one complete value (anything after it, or nothing at all, throws).
            return reader.BytesConsumed > 0 && reader.CurrentDepth == 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A file name that is safe to store and show: plain characters, no path parts, at most 200 characters, always ending in <paramref name="extension"/>.</summary>
    public static string SafeFileName(string raw, string extension) =>
        DocumentNames.FileName((raw ?? "").Replace("..", "_", StringComparison.Ordinal), extension);
}
