using System.Text;

namespace Verso.Rendering.Barcodes;

/// <summary>
/// QR code encoder (ISO/IEC 18004): byte mode only (the value as UTF-8), versions 1–40, the four error-correction levels,
/// the mask chosen by the standard's penalty rules. Written for Verso, no package.
/// </summary>
internal static class QrCode
{
    // Error-correction codewords per block and number of blocks, indexed [level][version] (index 0 unused).
    private static readonly int[][] EccPerBlock =
    [
        [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
        [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
    ];

    private static readonly int[][] BlockCount =
    [
        [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
        [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
        [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
        [-1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81],
    ];

    // The two format-information bits of each level.
    private static readonly int[] FormatBits = [1, 0, 3, 2];

    internal static BarcodeEncoder.Outcome Encode(string value, QrLevel level)
    {
        var data = Encoding.UTF8.GetBytes(value);
        var l = (int)level;

        var version = 0;
        for (var v = 1; v <= 40; v++)
        {
            var countBits = v <= 9 ? 8 : 16;
            var capacityBits = DataCodewords(v, l) * 8;
            if (4 + countBits + (data.Length * 8) <= capacityBits)
            {
                version = v;
                break;
            }
        }

        if (version == 0)
        {
            return BarcodeEncoder.Outcome.Fail("The value is too long for a QR code at this error-correction level.");
        }

        var bits = new List<bool>();
        void Append(int val, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                bits.Add(((val >> i) & 1) != 0);
            }
        }

        Append(0b0100, 4);
        Append(data.Length, version <= 9 ? 8 : 16);
        foreach (var b in data)
        {
            Append(b, 8);
        }

        var capacity = DataCodewords(version, l) * 8;
        Append(0, Math.Min(4, capacity - bits.Count));
        Append(0, (8 - (bits.Count % 8)) % 8);
        for (var pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11)
        {
            Append(pad, 8);
        }

        var codewords = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++)
        {
            if (bits[i])
            {
                codewords[i / 8] |= (byte)(0x80 >> (i % 8));
            }
        }

        var all = AddEccAndInterleave(codewords, version, l);
        var size = (version * 4) + 17;
        var grid = new Grid(size);
        grid.DrawFunctionPatterns(version);
        grid.DrawCodewords(all);

        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            grid.ApplyMask(mask);
            grid.DrawFormatBits(l, mask);
            var penalty = grid.Penalty();
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
            }

            grid.ApplyMask(mask); // XOR again: undo
        }

        grid.ApplyMask(bestMask);
        grid.DrawFormatBits(l, bestMask);

        var rows = new List<bool[]>(size);
        for (var y = 0; y < size; y++)
        {
            var row = new bool[size];
            for (var x = 0; x < size; x++)
            {
                row[x] = grid.Dark[y, x];
            }

            rows.Add(row);
        }

        return new BarcodeEncoder.Outcome(new BarcodeSymbol(rows, value, false, 4), null);
    }

    internal static int FormatInfo(int levelIndex, int mask) => Grid.FormatBitsValue(levelIndex, mask);

    internal static int VersionInfo(int version) => Grid.VersionBitsValue(version);

    private static int RawModules(int version)
    {
        var result = (((16 * version) + 128) * version) + 64;
        if (version >= 2)
        {
            var align = (version / 7) + 2;
            result -= (((25 * align) - 10) * align) - 55;
            if (version >= 7)
            {
                result -= 36;
            }
        }

        return result;
    }

    private static int DataCodewords(int version, int level) =>
        (RawModules(version) / 8) - (EccPerBlock[level][version] * BlockCount[level][version]);

    private static byte[] AddEccAndInterleave(byte[] data, int version, int level)
    {
        var blocks = BlockCount[level][version];
        var eccLen = EccPerBlock[level][version];
        var raw = RawModules(version) / 8;
        var shortBlocks = blocks - (raw % blocks);
        var shortLen = raw / blocks;

        var divisor = ReedSolomonDivisor(eccLen);
        var all = new List<byte[]>(blocks);
        for (int i = 0, k = 0; i < blocks; i++)
        {
            var dataLen = shortLen - eccLen + (i < shortBlocks ? 0 : 1);
            var dat = data.AsSpan(k, dataLen).ToArray();
            k += dataLen;
            var ecc = ReedSolomonRemainder(dat, divisor);
            var block = new byte[shortLen + 1];
            Array.Copy(dat, block, dat.Length);
            Array.Copy(ecc, 0, block, shortLen + 1 - eccLen, eccLen);
            all.Add(block);
        }

        var result = new List<byte>(raw);
        for (var i = 0; i <= shortLen; i++)
        {
            for (var j = 0; j < blocks; j++)
            {
                // A short block has no data byte at this column (its slot is the padding before the ECC bytes).
                if (i != shortLen - eccLen || j >= shortBlocks)
                {
                    result.Add(all[j][i]);
                }
            }
        }

        return [.. result];
    }

    internal static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = (byte)Multiply(result[j], root);
                if (j + 1 < degree)
                {
                    result[j] ^= result[j + 1];
                }
            }

            root = Multiply(root, 0x02);
        }

        return result;
    }

    internal static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++)
            {
                result[i] ^= (byte)Multiply(divisor[i], factor);
            }
        }

        return result;
    }

    internal static int Multiply(int x, int y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }

        return z;
    }

    private sealed class Grid(int size)
    {
        public bool[,] Dark { get; } = new bool[size, size];
        private readonly bool[,] _function = new bool[size, size];
        private int _version;

        private void Set(int x, int y, bool dark, bool function = true)
        {
            Dark[y, x] = dark;
            if (function)
            {
                _function[y, x] = true;
            }
        }

        public void DrawFunctionPatterns(int version)
        {
            _version = version;
            for (var i = 0; i < size; i++)
            {
                Set(6, i, i % 2 == 0);
                Set(i, 6, i % 2 == 0);
            }

            DrawFinder(3, 3);
            DrawFinder(size - 4, 3);
            DrawFinder(3, size - 4);

            var positions = AlignmentPositions(version);
            for (var a = 0; a < positions.Count; a++)
            {
                for (var b = 0; b < positions.Count; b++)
                {
                    if ((a == 0 && b == 0) || (a == 0 && b == positions.Count - 1) || (a == positions.Count - 1 && b == 0))
                    {
                        continue;
                    }

                    DrawAlignment(positions[a], positions[b]);
                }
            }

            DrawFormatBits(0, 0); // reserves the format areas; the real bits are drawn once the mask is chosen
            DrawVersion();
        }

        private void DrawFinder(int cx, int cy)
        {
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    var x = cx + dx;
                    var y = cy + dy;
                    if (x >= 0 && x < size && y >= 0 && y < size)
                    {
                        Set(x, y, dist != 2 && dist != 4);
                    }
                }
            }
        }

        private void DrawAlignment(int cx, int cy)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    Set(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            }
        }

        private List<int> AlignmentPositions(int version)
        {
            if (version == 1)
            {
                return [];
            }

            var count = (version / 7) + 2;
            var step = (((version * 8) + (count * 3) + 5) / ((count * 4) - 4)) * 2;
            var result = new List<int> { 6 };
            for (var pos = size - 7; result.Count < count; pos -= step)
            {
                result.Insert(1, pos);
            }

            return result;
        }

        internal static int FormatBitsValue(int levelIndex, int mask)
        {
            var data = (FormatBits[levelIndex] << 3) | mask;
            var rem = data;
            for (var i = 0; i < 10; i++)
            {
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            }

            return ((data << 10) | rem) ^ 0x5412;
        }

        internal static int VersionBitsValue(int version)
        {
            var rem = version;
            for (var i = 0; i < 12; i++)
            {
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            }

            return (version << 12) | rem;
        }

        public void DrawFormatBits(int levelIndex, int mask)
        {
            var bits = FormatBitsValue(levelIndex, mask);
            static bool Bit(int v, int i) => ((v >> i) & 1) != 0;
            for (var i = 0; i <= 5; i++)
            {
                Set(8, i, Bit(bits, i));
            }

            Set(8, 7, Bit(bits, 6));
            Set(8, 8, Bit(bits, 7));
            Set(7, 8, Bit(bits, 8));
            for (var i = 9; i < 15; i++)
            {
                Set(14 - i, 8, Bit(bits, i));
            }

            for (var i = 0; i < 8; i++)
            {
                Set(size - 1 - i, 8, Bit(bits, i));
            }

            for (var i = 8; i < 15; i++)
            {
                Set(8, size - 15 + i, Bit(bits, i));
            }

            Set(8, size - 8, true);
        }

        private void DrawVersion()
        {
            if (_version < 7)
            {
                return;
            }

            var bits = VersionBitsValue(_version);
            for (var i = 0; i < 18; i++)
            {
                var bit = ((bits >> i) & 1) != 0;
                var a = size - 11 + (i % 3);
                var b = i / 3;
                Set(a, b, bit);
                Set(b, a, bit);
            }
        }

        public void DrawCodewords(byte[] data)
        {
            var i = 0;
            for (var right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                {
                    right = 5;
                }

                for (var vert = 0; vert < size; vert++)
                {
                    for (var j = 0; j < 2; j++)
                    {
                        var x = right - j;
                        var upward = ((right + 1) & 2) == 0;
                        var y = upward ? size - 1 - vert : vert;
                        if (!_function[y, x] && i < data.Length * 8)
                        {
                            Dark[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                            i++;
                        }
                    }
                }
            }
        }

        public void ApplyMask(int mask)
        {
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var invert = mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => ((x / 3) + (y / 2)) % 2 == 0,
                        5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                        6 => ((((x * y) % 2) + ((x * y) % 3)) % 2) == 0,
                        _ => ((((x + y) % 2) + ((x * y) % 3)) % 2) == 0,
                    };
                    if (invert && !_function[y, x])
                    {
                        Dark[y, x] ^= true;
                    }
                }
            }
        }

        public int Penalty()
        {
            var result = 0;

            // Runs of five or more same-coloured modules in a row or column.
            for (var pass = 0; pass < 2; pass++)
            {
                for (var a = 0; a < size; a++)
                {
                    var run = 1;
                    for (var b = 1; b < size; b++)
                    {
                        var same = pass == 0 ? Dark[a, b] == Dark[a, b - 1] : Dark[b, a] == Dark[b - 1, a];
                        if (same)
                        {
                            run++;
                            if (run == 5)
                            {
                                result += 3;
                            }
                            else if (run > 5)
                            {
                                result++;
                            }
                        }
                        else
                        {
                            run = 1;
                        }
                    }
                }
            }

            // 2x2 blocks of one colour.
            for (var y = 0; y < size - 1; y++)
            {
                for (var x = 0; x < size - 1; x++)
                {
                    var c = Dark[y, x];
                    if (c == Dark[y, x + 1] && c == Dark[y + 1, x] && c == Dark[y + 1, x + 1])
                    {
                        result += 3;
                    }
                }
            }

            // Finder-like patterns 1011101 with four light modules on one side.
            for (var pass = 0; pass < 2; pass++)
            {
                for (var a = 0; a < size; a++)
                {
                    for (var b = 0; b + 11 <= size; b++)
                    {
                        bool At(int k) => pass == 0 ? Dark[a, b + k] : Dark[b + k, a];
                        var core = At(0) && !At(1) && At(2) && At(3) && At(4) && !At(5) && At(6);
                        if (!core && !(At(4) && !At(5) && At(6) && At(7) && At(8) && !At(9) && At(10)))
                        {
                            continue;
                        }

                        if (core && !At(7) && !At(8) && !At(9) && !At(10))
                        {
                            result += 40;
                        }
                        else if (!core && !At(0) && !At(1) && !At(2) && !At(3))
                        {
                            result += 40;
                        }
                    }
                }
            }

            // Balance of dark and light modules.
            var dark = 0;
            foreach (var d in Dark)
            {
                if (d)
                {
                    dark++;
                }
            }

            var total = size * size;
            var k2 = (((Math.Abs((dark * 20) - (total * 10)) + total - 1) / total) - 1);
            result += Math.Max(k2, 0) * 10;
            return result;
        }
    }
}
