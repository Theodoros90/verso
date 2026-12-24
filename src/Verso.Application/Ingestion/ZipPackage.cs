using System.IO.Compression;

namespace Verso.Application.Ingestion;

/// <summary>One file read from an archive (ADR 0072): its number among the accepted files (1, 2, …), its name without folders, and its bytes.</summary>
public sealed record ZipEntryFile(int Number, string Name, byte[] Content, string Sha256);

/// <summary>Why an archive was refused: a stable <c>zip.*</c> code and a message that never quotes a name or content.</summary>
public sealed record ZipProblem(string Code, string Message);

/// <summary>The limits an archive is read within (ADR 0072, section 4; the time limit from addendum 1).</summary>
public sealed record ZipLimits(long MaxEntryBytes, int MaxEntries = ZipPackage.DefaultMaxEntries, long MaxTotalBytes = ZipPackage.DefaultMaxTotalBytes,
    int MaxRatio = ZipPackage.DefaultMaxRatio, int MaxSeconds = ZipPackage.DefaultMaxSeconds);

/// <summary>
/// Reads a <c>.zip</c> in memory (ADR 0072) with <see cref="ZipArchive"/>, no package. Nothing is ever written to disk, so an entry name can't reach a path;
/// names that are made to attack (<c>..</c>, absolute, a drive, control characters) refuse the whole ZIP anyway. Folders inside are flattened, junk
/// files (<c>__MACOSX</c>, <c>.DS_Store</c>, <c>Thumbs.db</c>, <c>desktop.ini</c>) skipped, encrypted ZIPs refused, and the sizes the ZIP declares are
/// never trusted: every entry is read through a counting loop that stops at the limits (<see cref="ArchiveRules"/>).
/// </summary>
public static class ZipPackage
{
    public const string Extension = ".zip";
    public const string ContentType = "application/zip";

    public const int DefaultMaxEntries = 100;
    public const long DefaultMaxTotalBytes = 100L * 1024 * 1024;

    /// <summary>All entries together may be at most this many times the ZIP's own size.</summary>
    public const int DefaultMaxRatio = 100;

    /// <summary>Unpacking one archive must finish within this many seconds (ADR 0072 addendum 1), checked between reads.</summary>
    public const int DefaultMaxSeconds = 30;

    public const int MaxNameLength = ArchiveRules.MaxNameLength;

    private const string Noun = "ZIP";

    private static readonly byte[] LocalHeader = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] EmptyHeader = [0x50, 0x4B, 0x05, 0x06];

    public static bool IsZipName(string? fileName) => (fileName ?? "").EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the bytes begin like a ZIP with at least one entry (<c>PK\x03\x04</c>).</summary>
    public static bool LooksLikeZip(ReadOnlySpan<byte> content) => content.StartsWith(LocalHeader);

    /// <summary>True for a ZIP with no entries at all (<c>PK\x05\x06</c> first).</summary>
    public static bool IsEmptyZip(ReadOnlySpan<byte> content) => content.StartsWith(EmptyHeader);

    /// <summary>
    /// The ZIP's files in the order they are stored, or the one problem that refuses it. The ZIP must hold at least one file that isn't junk
    /// (<c>zip.no_entries</c>). Duplicate names (after folders are dropped) are numbered: <c>a.pdf</c>, <c>a (2).pdf</c>.
    /// </summary>
    public static (IReadOnlyList<ZipEntryFile>? Entries, ZipProblem? Problem) Unpack(byte[] content, ZipLimits limits)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(limits);
        if (IsEmptyZip(content))
        {
            return (null, ArchiveRules.NoEntries(Noun));
        }

        if (!LooksLikeZip(content))
        {
            return (null, Unreadable);
        }

        var deadline = ArchiveRules.Deadline(limits);
        var totalLimit = ArchiveRules.TotalLimit(limits, content.LongLength);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            var files = new List<ZipArchiveEntry>();
            foreach (var entry in archive.Entries)
            {
                if (ArchiveRules.NameProblem(entry.FullName, Noun) is { } problem)
                {
                    return (null, problem);
                }

                if (IsDirectory(entry) || ArchiveRules.IsJunk(entry.FullName))
                {
                    continue;
                }

                if (entry.IsEncrypted)
                {
                    return (null, new("zip.encrypted", "The ZIP is protected with a password. Verso doesn't open password-protected ZIPs."));
                }

                files.Add(entry);
                if (files.Count > limits.MaxEntries)
                {
                    return (null, ArchiveRules.TooManyEntries(Noun, limits));
                }
            }

            if (files.Count == 0)
            {
                return (null, ArchiveRules.NoEntries(Noun));
            }

            var result = new List<ZipEntryFile>(files.Count);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in files)
            {
                var number = result.Count + 1;
                byte[]? bytes;
                ArchiveRules.Over over;
                using (var stream = entry.Open())
                {
                    (bytes, over) = ArchiveRules.Read(stream, limits.MaxEntryBytes, totalLimit - total, deadline);
                }

                if (bytes is null)
                {
                    return (null, ArchiveRules.OverProblem(over, Noun, number, limits, totalLimit));
                }

                total += bytes.LongLength;
                result.Add(ArchiveRules.Entry(number, entry.FullName, bytes, names));
            }

            return (result, null);
        }
        catch (InvalidDataException)
        {
            return (null, Unreadable);
        }
        catch (NotSupportedException)
        {
            return (null, Unreadable);
        }
    }

    private static readonly ZipProblem Unreadable =
        new("zip.unreadable", "The ZIP can't be read: it is damaged, or a file in it is compressed in a way Verso can't read (stored, Deflate and Deflate64 only).");

    /// <summary>Names that are made to attack refuse the whole ZIP; the message gives no name.</summary>
    internal static ZipProblem? NameProblem(string fullName) => ArchiveRules.NameProblem(fullName, Noun);

    private static bool IsDirectory(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || (entry.Name.Length == 0);
}
