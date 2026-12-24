using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Readers;
using Verso.Application.Ingestion;

namespace Verso.Archives;

/// <summary>
/// Reads 7z and RAR archives in memory with SharpCompress (ADR 0072 addendum 1), by the same rules as a ZIP (<see cref="ArchiveRules"/>): names are
/// checked and folders flattened, junk skipped, nested archives left to the input, and every entry read through Verso's counting loop within the
/// limits and the time limit. Never given a password (an encrypted file or encrypted names refuse the archive), never writes to disk, refuses split
/// RAR archives, and checks a 7z's start header itself first (<see cref="SevenZipGuard"/>). In a solid archive every file is decompressed in order,
/// junk included, and all of it counts against the total limit.
/// </summary>
public sealed class SharpCompressArchiveReader : IArchiveReader
{
    public (IReadOnlyList<ZipEntryFile>? Entries, ZipProblem? Problem) Unpack(ArchiveFormat format, byte[] content, ZipLimits limits)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(limits);
        if (format == ArchiveFormat.Zip)
        {
            return ZipPackage.Unpack(content, limits);
        }

        var noun = ArchiveFormats.Noun(format);
        if (!ArchiveFormats.LooksLike(format, content) || (format == ArchiveFormat.SevenZip && !SevenZipGuard.HeaderIsSane(content)))
        {
            return (null, Unreadable(noun));
        }

        var deadline = ArchiveRules.Deadline(limits);
        var totalLimit = ArchiveRules.TotalLimit(limits, content.LongLength);
        try
        {
            using var stream = new MemoryStream(content, writable: false);
            var options = new ReaderOptions { LeaveStreamOpen = true, LookForHeader = false };
            using var archive = format == ArchiveFormat.SevenZip ? SevenZipArchive.OpenArchive(stream, options) : (IArchive)RarArchive.OpenArchive(stream, options);
            if (archive is RarArchive rar && rar.Volumes.OfType<RarVolume>().Any(v => v.IsMultiVolume))
            {
                return (null, MultiVolume);
            }

            // First pass, on the headers only: the same order of checks as a ZIP, so nothing is decompressed for an archive refused by its names.
            var files = 0;
            foreach (var entry in archive.Entries)
            {
                if (ArchiveRules.NameProblem(entry.Key ?? "", noun) is { } problem)
                {
                    return (null, problem);
                }

                if (entry.IsSplitAfter || entry.VolumeIndexFirst != entry.VolumeIndexLast)
                {
                    return (null, MultiVolume);
                }

                if (Skipped(entry))
                {
                    continue;
                }

                if (entry.IsEncrypted)
                {
                    return (null, ArchiveRules.Encrypted(noun));
                }

                if (!ArchiveRules.IsJunk(entry.Key!) && ++files > limits.MaxEntries)
                {
                    return (null, ArchiveRules.TooManyEntries(noun, limits));
                }
            }

            if (archive.IsEncrypted)
            {
                return (null, ArchiveRules.Encrypted(noun));
            }

            if (files == 0)
            {
                return (null, ArchiveRules.NoEntries(noun));
            }

            var result = new List<ZipEntryFile>(files);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;

            ZipProblem? Take(IEntry entry, Func<Stream> open)
            {
                if (Skipped(entry))
                {
                    return null;
                }

                var junk = ArchiveRules.IsJunk(entry.Key!);
                var number = result.Count + 1;
                byte[]? bytes;
                ArchiveRules.Over over;
                using (var entryStream = open())
                {
                    // Junk is still read (a solid archive decompresses it anyway) and counted against the total, then dropped.
                    (bytes, over) = ArchiveRules.Read(entryStream, junk ? totalLimit - total : limits.MaxEntryBytes, totalLimit - total, deadline);
                }

                if (bytes is null)
                {
                    return ArchiveRules.OverProblem(junk && over == ArchiveRules.Over.Entry ? ArchiveRules.Over.Total : over, noun, number, limits, totalLimit);
                }

                total += bytes.LongLength;
                if (!junk)
                {
                    result.Add(ArchiveRules.Entry(number, entry.Key!, bytes, names));
                }

                return null;
            }

            if (format == ArchiveFormat.SevenZip || archive.IsSolid)
            {
                // 7z (and a solid RAR) is read in order through one reader, so each solid block is decompressed once.
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    if (Take(reader.Entry, reader.OpenEntryStream) is { } problem)
                    {
                        return (null, problem);
                    }
                }
            }
            else
            {
                foreach (var entry in archive.Entries)
                {
                    if (Take(entry, entry.OpenEntryStream) is { } problem)
                    {
                        return (null, problem);
                    }
                }
            }

            return result.Count == 0 ? (null, ArchiveRules.NoEntries(noun)) : (result, null);
        }
        catch (CryptographicException)
        {
            return (null, ArchiveRules.Encrypted(noun));
        }
        catch (Exception ex) when (ex is MultiVolumeExtractionException or MultipartStreamRequiredException)
        {
            return (null, MultiVolume);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // A damaged or truncated archive, or one compressed in a way SharpCompress can't read; SharpCompress reports these with many exception types.
            return (null, Unreadable(noun));
        }
    }

    /// <summary>Directories and links carry no file: they are passed over, as a ZIP's folder entries are.</summary>
    private static bool Skipped(IEntry entry) =>
        entry.IsDirectory || !string.IsNullOrEmpty(entry.LinkTarget) || (entry is RarArchiveEntry { IsRedir: true }) || string.IsNullOrEmpty(entry.Key)
        || entry.Key.EndsWith('/') || entry.Key.EndsWith('\\');

    private static ZipProblem Unreadable(string noun) =>
        new("zip.unreadable", $"The {noun} can't be read: it is damaged, or compressed in a way Verso can't read.");

    private static readonly ZipProblem MultiVolume =
        new("zip.multi_volume", "The RAR archive is one part of an archive split into several files. Verso reads only archives sent as one file.");
}
