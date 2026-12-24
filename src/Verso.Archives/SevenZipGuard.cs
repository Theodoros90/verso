using System.Buffers.Binary;

namespace Verso.Archives;

/// <summary>
/// Checks a 7z file's 32-byte signature header before SharpCompress sees it (ADR 0072 addendum 1, section 3). SharpCompress 0.50.12 allocates the
/// size the header declares for the next header before checking it against the file (GHSA-7JCQ-G98G-83V5); Verso refuses a file whose next header
/// doesn't lie inside the file or is over <see cref="MaxNextHeaderBytes"/>, so the library can only allocate in proportion to the file's real size.
/// </summary>
internal static class SevenZipGuard
{
    public const int SignatureHeaderBytes = 32;

    public const long MaxNextHeaderBytes = 1024 * 1024;

    /// <summary>True when the declared next header lies inside the file and is at most 1 MB.</summary>
    public static bool HeaderIsSane(ReadOnlySpan<byte> content)
    {
        if (content.Length < SignatureHeaderBytes)
        {
            return false;
        }

        var offset = BinaryPrimitives.ReadUInt64LittleEndian(content[12..20]);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(content[20..28]);
        var room = (ulong)(content.Length - SignatureHeaderBytes);
        return size <= MaxNextHeaderBytes && offset <= room && size <= room - offset;
    }
}
