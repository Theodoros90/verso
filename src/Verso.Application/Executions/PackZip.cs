using System.IO.Compression;

namespace Verso.Application.Executions;

/// <summary>One file of an Assemble document pack: its file name and bytes.</summary>
public sealed record PackPart(string FileName, byte[] Content);

/// <summary>
/// The ZIP package of an Assemble document pack (ADR 0035), built with the BCL's <see cref="ZipArchive"/>: one flat entry per part, in order, under
/// its file name (no folders: any path in a name is dropped); a repeated name, ignoring case, becomes <c>name (2).ext</c>.
/// </summary>
public static class PackZip
{
    public static byte[] Build(IReadOnlyList<PackPart> parts, DateTimeOffset now)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                var entry = archive.CreateEntry(UniqueName(FlatName(part.FileName), used), CompressionLevel.Optimal);
                // A ZIP stores the clock time and readers take it as local time: write the local clock so the instant reads back unchanged.
                entry.LastWriteTime = now.ToLocalTime();
                using var stream = entry.Open();
                stream.Write(part.Content);
            }
        }

        return output.ToArray();
    }

    private static string FlatName(string fileName)
    {
        var name = fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        return name.Length == 0 || name.Trim('.').Length == 0 ? "document" : name;
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name))
        {
            return name;
        }

        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} ({n}){extension}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
