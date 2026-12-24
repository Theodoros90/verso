using System.Diagnostics;
using System.Security.Cryptography;

namespace Verso.Application.Ingestion;

/// <summary>The archive formats an input can unpack (ADR 0072 and addendum 1).</summary>
public enum ArchiveFormat
{
    Zip,
    SevenZip,
    Rar,
}

/// <summary>Names, leading bytes and wording of each <see cref="ArchiveFormat"/>.</summary>
public static class ArchiveFormats
{
    public const string SevenZipExtension = ".7z";
    public const string RarExtension = ".rar";
    public const string SevenZipContentType = "application/x-7z-compressed";
    public const string RarContentType = "application/vnd.rar";

    private static readonly byte[] SevenZipSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static readonly byte[] Rar4Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
    private static readonly byte[] Rar5Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

    /// <summary>The format a file name says, by its extension, or null for anything that isn't an archive Verso knows.</summary>
    public static ArchiveFormat? Of(string? fileName)
    {
        var name = fileName ?? "";
        return name.EndsWith(ZipPackage.Extension, StringComparison.OrdinalIgnoreCase) ? ArchiveFormat.Zip
            : name.EndsWith(SevenZipExtension, StringComparison.OrdinalIgnoreCase) ? ArchiveFormat.SevenZip
            : name.EndsWith(RarExtension, StringComparison.OrdinalIgnoreCase) ? ArchiveFormat.Rar
            : null;
    }

    public static bool IsArchiveName(string? fileName) => Of(fileName) is not null;

    public static string Extension(ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => SevenZipExtension,
        ArchiveFormat.Rar => RarExtension,
        _ => ZipPackage.Extension,
    };

    /// <summary>The value of <c>zip.format</c> in run data and of <c>format</c> in the audit: <c>zip</c>, <c>7z</c> or <c>rar</c>.</summary>
    public static string Code(ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => "7z",
        ArchiveFormat.Rar => "rar",
        _ => "zip",
    };

    /// <summary>How messages name the archive: "ZIP", "7z archive", "RAR archive".</summary>
    public static string Noun(ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => "7z archive",
        ArchiveFormat.Rar => "RAR archive",
        _ => "ZIP",
    };

    /// <summary>True when the bytes begin as the format's files do (a ZIP with at least one entry; a 7z; a RAR4 or RAR5).</summary>
    public static bool LooksLike(ArchiveFormat format, ReadOnlySpan<byte> content) => format switch
    {
        ArchiveFormat.SevenZip => content.StartsWith(SevenZipSignature),
        ArchiveFormat.Rar => content.StartsWith(Rar4Signature) || content.StartsWith(Rar5Signature),
        _ => ZipPackage.LooksLikeZip(content),
    };
}

/// <summary>
/// Reads 7z and RAR archives (ADR 0072 addendum 1). Implemented in <c>Verso.Archives</c> on SharpCompress and registered by the API and the Worker;
/// ZIP never goes through it (<see cref="ZipPackage"/>, BCL only). Never given a password, never writes to disk.
/// </summary>
public interface IArchiveReader
{
    (IReadOnlyList<ZipEntryFile>? Entries, ZipProblem? Problem) Unpack(ArchiveFormat format, byte[] content, ZipLimits limits);
}

/// <summary>One entry point for every format: ZIP through the BCL, 7z and RAR through the <see cref="IArchiveReader"/> when the process has one.</summary>
public static class ArchivePackage
{
    public static (IReadOnlyList<ZipEntryFile>? Entries, ZipProblem? Problem) Unpack(ArchiveFormat format, byte[] content, ZipLimits limits, IArchiveReader? reader)
    {
        if (format == ArchiveFormat.Zip)
        {
            return ZipPackage.Unpack(content, limits);
        }

        return reader is null
            ? (null, new ZipProblem("zip.unreadable", $"This Verso process can't read a {ArchiveFormats.Noun(format)}."))
            : reader.Unpack(format, content, limits);
    }
}

/// <summary>
/// The rules every archive is read by (ADR 0072 sections 3 and 4, addendum 1): names made to attack refuse the whole archive, folders are flattened,
/// junk is skipped, repeated names numbered, and every entry is read through a counting loop that stops at the limits and at the time limit. The sizes
/// an archive declares are never used.
/// </summary>
public static class ArchiveRules
{
    public const int MaxNameLength = 260;

    private static readonly HashSet<string> JunkNames = new(StringComparer.OrdinalIgnoreCase) { ".DS_Store", "Thumbs.db", "desktop.ini" };

    /// <summary>Why an entry's read stopped early.</summary>
    public enum Over
    {
        None,
        Entry,
        Total,
        Time,
    }

    /// <summary>When the time to read the archive runs out: <see cref="Stopwatch"/> ticks.</summary>
    public static long Deadline(ZipLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return Stopwatch.GetTimestamp() + (long)(Math.Max(0, limits.MaxSeconds) * (double)Stopwatch.Frequency); // 0: already over (tests)
    }

    public static long TotalLimit(ZipLimits limits, long archiveBytes)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return Math.Min(limits.MaxTotalBytes, Math.Max(1, archiveBytes) * limits.MaxRatio);
    }

    /// <summary>The stream's bytes, read until its end or one byte past a limit, or until the deadline passes (checked between reads).</summary>
    public static (byte[]? Bytes, Over Over) Read(Stream stream, long maxEntry, long remainingTotal, long deadline)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var limit = Math.Max(0, Math.Min(maxEntry, remainingTotal));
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

            if (Stopwatch.GetTimestamp() > deadline)
            {
                return (null, Over.Time);
            }
        }

        return (buffer.ToArray(), Over.None);
    }

    /// <summary>The problem for an entry read that stopped early.</summary>
    public static ZipProblem OverProblem(Over over, string noun, int number, ZipLimits limits, long totalLimit) => over switch
    {
        Over.Entry => new("zip.entry_too_large", $"File {number} in the {noun} is larger than {limits.MaxEntryBytes:N0} bytes once unpacked."),
        Over.Time => TimedOut(noun, limits),
        _ => new("zip.too_large", $"The files in the {noun} are larger than {totalLimit:N0} bytes together once unpacked."),
    };

    public static ZipProblem TimedOut(string noun, ZipLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return new("zip.timeout", $"The {noun} took longer than {limits.MaxSeconds} seconds to unpack.");
    }

    public static ZipProblem NoEntries(string noun) => new("zip.no_entries", $"The {noun} holds no files.");

    public static ZipProblem TooManyEntries(string noun, ZipLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return new("zip.too_many_entries", $"The {noun} holds more than {limits.MaxEntries} files.");
    }

    public static ZipProblem Encrypted(string noun) =>
        new("zip.encrypted", $"The {noun} is protected with a password. Verso doesn't open password-protected archives.");

    /// <summary>Names that are made to attack refuse the whole archive; the message gives no name.</summary>
    public static ZipProblem? NameProblem(string fullName, string noun = "ZIP")
    {
        ArgumentNullException.ThrowIfNull(fullName);
        var bad = fullName.Length > MaxNameLength
            || fullName.Any(c => char.IsControl(c))
            || fullName.StartsWith('/') || fullName.StartsWith('\\')
            || fullName.Contains(':', StringComparison.Ordinal)
            || fullName.Split('/', '\\').Any(part => part == "..");
        return bad
            ? new("zip.entry_name", $"A file in the {noun} has a name Verso refuses: a path going up (..), starting at the root or a drive, or with control characters.")
            : null;
    }

    public static bool IsJunk(string fullName)
    {
        ArgumentNullException.ThrowIfNull(fullName);
        var parts = fullName.Split('/', '\\');
        return parts.Any(p => p.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)) || JunkNames.Contains(parts[^1]);
    }

    public static string FinalName(string fullName)
    {
        ArgumentNullException.ThrowIfNull(fullName);
        return fullName.Split('/', '\\')[^1];
    }

    /// <summary>The name, or the name numbered (<c>a (2).pdf</c>) when an earlier entry already has it.</summary>
    public static string UniqueName(string name, HashSet<string> taken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(taken);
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

    public static ZipEntryFile Entry(int number, string fullName, byte[] bytes, HashSet<string> taken) =>
        new(number, UniqueName(FinalName(fullName), taken), bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
}
