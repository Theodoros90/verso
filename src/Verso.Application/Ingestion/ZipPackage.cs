using System.IO.Compression;
using System.Security.Cryptography;

namespace Verso.Application.Ingestion;

/// <summary>One file read from a ZIP (ADR 0072): its number among the accepted files (1, 2, …), its name without folders, and its bytes.</summary>
public sealed record ZipEntryFile(int Number, string Name, byte[] Content, string Sha256);

/// <summary>Why a ZIP was refused: a stable <c>zip.*</c> code and a message that never quotes a name or content.</summary>
public sealed record ZipProblem(string Code, string Message);

/// <summary>The limits a ZIP is read within (ADR 0072, section 4).</summary>
public sealed record ZipLimits(long MaxEntryBytes, int MaxEntries = ZipPackage.DefaultMaxEntries, long MaxTotalBytes = ZipPackage.DefaultMaxTotalBytes,
    int MaxRatio = ZipPackage.DefaultMaxRatio);

/// <summary>
/// Reads a <c>.zip</c> in memory (ADR 0072) with <see cref="ZipArchive"/>, no package. Nothing is ever written to disk, so an entry name can't reach a path;
/// names that are made to attack (<c>..</c>, absolute, a drive, control characters) refuse the whole ZIP anyway. Folders inside are flattened, junk
/// files (<c>__MACOSX</c>, <c>.DS_Store</c>, <c>Thumbs.db</c>, <c>desktop.ini</c>) skipped, encrypted ZIPs refused, and the sizes the ZIP declares are
/// never trusted: every entry is read through a counting loop that stops at the limits.
/// </summary>
public static class ZipPackage
{
    public const string Extension = ".zip";
    public const string ContentType = "application/zip";

    public const int DefaultMaxEntries = 100;
    public const long DefaultMaxTotalBytes = 100L * 1024 * 1024;

    /// <summary>All entries together may be at most this many times the ZIP's own size.</summary>
    public const int DefaultMaxRatio = 100;

    public const int MaxNameLength = 260;

    private static readonly byte[] LocalHeader = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] EmptyHeader = [0x50, 0x4B, 0x05, 0x06];

    private static readonly HashSet<string> JunkNames = new(StringComparer.OrdinalIgnoreCase) { ".DS_Store", "Thumbs.db", "desktop.ini" };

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
            return (null, new("zip.no_entries", "The ZIP holds no files."));
        }

        if (!LooksLikeZip(content))
        {
            return (null, Unreadable);
        }

        var totalLimit = Math.Min(limits.MaxTotalBytes, Math.Max(1, content.LongLength) * limits.MaxRatio);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            var files = new List<ZipArchiveEntry>();
            foreach (var entry in archive.Entries)
            {
                if (NameProblem(entry.FullName) is { } problem)
                {
                    return (null, problem);
                }

                if (IsDirectory(entry) || IsJunk(entry.FullName))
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
                    return (null, new("zip.too_many_entries", $"The ZIP holds more than {limits.MaxEntries} files."));
                }
            }

            if (files.Count == 0)
            {
                return (null, new("zip.no_entries", "The ZIP holds no files."));
            }

            var result = new List<ZipEntryFile>(files.Count);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in files)
            {
                var number = result.Count + 1;
                var (bytes, over) = Read(entry, limits.MaxEntryBytes, totalLimit - total);
                if (bytes is null)
                {
                    return (null, over == Over.Entry
                        ? new("zip.entry_too_large", $"File {number} in the ZIP is larger than {limits.MaxEntryBytes:N0} bytes once unpacked.")
                        : new("zip.too_large", $"The files in the ZIP are larger than {totalLimit:N0} bytes together once unpacked."));
                }

                total += bytes.LongLength;
                result.Add(new ZipEntryFile(number, UniqueName(FinalName(entry.FullName), names), bytes, Convert.ToHexStringLower(SHA256.HashData(bytes))));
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

    private enum Over
    {
        None,
        Entry,
        Total,
    }

    /// <summary>The entry's bytes, read until its end or one byte past a limit; the size it declares is never used.</summary>
    private static (byte[]? Bytes, Over Over) Read(ZipArchiveEntry entry, long maxEntry, long remainingTotal)
    {
        var limit = Math.Min(maxEntry, remainingTotal);
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        long read = 0;
        int n;
        while ((n = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, limit + 1 - read))) > 0)
        {
            buffer.Write(chunk, 0, n);
            read += n;
            if (read > limit)
            {
                return (null, read > maxEntry ? Over.Entry : Over.Total);
            }
        }

        return (buffer.ToArray(), Over.None);
    }

    /// <summary>Names that are made to attack refuse the whole ZIP; the message gives no name.</summary>
    internal static ZipProblem? NameProblem(string fullName)
    {
        var bad = fullName.Length > MaxNameLength
            || fullName.Any(c => char.IsControl(c))
            || fullName.StartsWith('/') || fullName.StartsWith('\\')
            || fullName.Contains(':', StringComparison.Ordinal)
            || fullName.Split('/', '\\').Any(part => part == "..");
        return bad
            ? new("zip.entry_name", "A file in the ZIP has a name Verso refuses: a path going up (..), starting at the root or a drive, or with control characters.")
            : null;
    }

    private static bool IsDirectory(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || (entry.Name.Length == 0);

    private static bool IsJunk(string fullName)
    {
        var parts = fullName.Split('/', '\\');
        return parts.Any(p => p.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)) || JunkNames.Contains(parts[^1]);
    }

    private static string FinalName(string fullName) => fullName.Split('/', '\\')[^1];

    private static string UniqueName(string name, HashSet<string> taken)
    {
        if (taken.Add(name))
        {
            return name;
        }

        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){extension}";
            if (taken.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
