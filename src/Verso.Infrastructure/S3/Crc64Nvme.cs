namespace Verso.Infrastructure.S3;

/// <summary>CRC-64/NVME, the checksum Amazon S3 adds to files by itself (ADR 0099, point 3). It finds a damaged download; it is no protection against anyone.</summary>
internal static class Crc64Nvme
{
    private const ulong Polynomial = 0x9A6C9329AC4BC9B5; // 0xAD93D23594C93659, bits reversed
    private static readonly ulong[] Table = BuildTable();

    internal static ulong Compute(ReadOnlySpan<byte> bytes)
    {
        var crc = ulong.MaxValue;
        foreach (var b in bytes)
        {
            crc = Table[(byte)crc ^ b] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static ulong[] BuildTable()
    {
        var table = new ulong[256];
        for (var i = 0; i < table.Length; i++)
        {
            var value = (ulong)i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ Polynomial;
            }

            table[i] = value;
        }

        return table;
    }
}
