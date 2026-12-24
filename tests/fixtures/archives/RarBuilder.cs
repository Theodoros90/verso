using System.Text;

namespace Verso.TestFixtures;

/// <summary>
/// Builds small synthetic RAR archives in memory for the tests of ADR 0072 addendum 1. Verso can't make RAR files (SharpCompress only reads them, and
/// the RAR tool is licensed), so these are written byte by byte from RARLAB's published format descriptions: RAR 4 (marker, main header 0x73, file
/// headers 0x74 with the stored method 0x30, end block 0x7B; each header's CRC is the low 16 bits of a CRC-32) and RAR 5 (signature, vint-sized
/// headers with a CRC-32: main 1, file 2 with the stored method, end 5). Files are stored, never compressed; flags let a test mark a file encrypted
/// or split, or the archive solid, a volume or header-encrypted. Linked into Verso.UnitTests and Verso.Api.Tests.
/// </summary>
internal static class RarBuilder
{
    /// <summary>RAR 4 main header flags.</summary>
    public const int Rar4Volume = 0x0001, Rar4Solid = 0x0008, Rar4HeadersEncrypted = 0x0080, Rar4FirstVolume = 0x0100;

    /// <summary>RAR 4 file header flags.</summary>
    public const int Rar4SplitAfter = 0x0002, Rar4Encrypted = 0x0004;

    /// <summary>RAR 5 main archive flags.</summary>
    public const int Rar5Volume = 0x0001;

    /// <summary>RAR 5 header flag: the file's data continues in the next volume.</summary>
    public const int Rar5SplitAfter = 0x0010;

    private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
        {
            c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }

        return c;
    })];

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        }

        return c ^ 0xFFFFFFFFu;
    }

    public static byte[] Rar4(params (string Name, byte[] Data)[] files) => Rar4(0, [.. files.Select(f => (f.Name, f.Data, 0))]);

    public static byte[] Rar4(int mainFlags, params (string Name, byte[] Data, int Flags)[] files)
    {
        var o = new List<byte> { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 };
        var main = new List<byte>();
        U16(main, 0);
        U32(main, 0);
        o.AddRange(Head4(0x73, mainFlags, main));
        foreach (var (name, data, flags) in files)
        {
            var n = Encoding.ASCII.GetBytes(name.Replace('/', '\\'));
            var h = new List<byte>();
            U32(h, (uint)data.Length); // packed size (stored)
            U32(h, (uint)data.Length); // unpacked size
            h.Add(2); // host OS: Windows
            U32(h, Crc32(data));
            U32(h, 0x5B580000); // a DOS time in 2025
            h.Add(20); // version needed: 2.0
            h.Add(0x30); // method: stored
            U16(h, n.Length);
            U32(h, 0x20); // attributes: archive
            h.AddRange(n);
            o.AddRange(Head4(0x74, 0x8000 | flags, h)); // 0x8000: the packed size follows the header
            o.AddRange(data);
        }

        o.AddRange(Head4(0x7B, 0x4000, []));
        return [.. o];
    }

    public static byte[] Rar5(params (string Name, byte[] Data)[] files) => Rar5(0, [.. files.Select(f => (f.Name, f.Data, 0))]);

    public static byte[] Rar5(int archiveFlags, params (string Name, byte[] Data, int HeadFlags)[] files)
    {
        var o = new List<byte> { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 };
        var main = new List<byte>();
        V(main, 1); // type: main archive header
        V(main, 0); // header flags
        V(main, (ulong)archiveFlags);
        o.AddRange(Head5(main));
        foreach (var (name, data, headFlags) in files)
        {
            var n = Encoding.UTF8.GetBytes(name);
            var h = new List<byte>();
            V(h, 2); // type: file header
            V(h, (ulong)(0x0002 | headFlags)); // 0x0002: a data area follows
            V(h, (ulong)data.Length); // data size
            V(h, 0x0004); // file flags: the CRC-32 is present
            V(h, (ulong)data.Length); // unpacked size
            V(h, 0x20); // attributes
            U32(h, Crc32(data));
            V(h, 0); // compression: version 0, stored
            V(h, 0); // host OS: Windows
            V(h, (ulong)n.Length);
            h.AddRange(n);
            o.AddRange(Head5(h));
            o.AddRange(data);
        }

        var end = new List<byte>();
        V(end, 5);
        V(end, 0);
        V(end, (archiveFlags & Rar5Volume) != 0 ? 1UL : 0UL); // 0x0001: not the last volume
        o.AddRange(Head5(end));
        return [.. o];
    }

    private static byte[] Head4(byte type, int flags, List<byte> body)
    {
        var h = new List<byte> { type };
        U16(h, flags);
        U16(h, 7 + body.Count);
        h.AddRange(body);
        var crc = (int)(Crc32([.. h]) & 0xFFFF);
        var r = new List<byte>();
        U16(r, crc);
        r.AddRange(h);
        return [.. r];
    }

    private static byte[] Head5(List<byte> data)
    {
        var sized = new List<byte>();
        V(sized, (ulong)data.Count);
        sized.AddRange(data);
        var r = new List<byte>();
        U32(r, Crc32([.. sized]));
        r.AddRange(sized);
        return [.. r];
    }

    private static void U16(List<byte> l, int v)
    {
        l.Add((byte)v);
        l.Add((byte)(v >> 8));
    }

    private static void U32(List<byte> l, uint v)
    {
        for (var i = 0; i < 4; i++)
        {
            l.Add((byte)(v >> (8 * i)));
        }
    }

    private static void V(List<byte> l, ulong v)
    {
        do
        {
            var b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0)
            {
                b |= 0x80;
            }

            l.Add(b);
        }
        while (v != 0);
    }
}
