using System.Text;

namespace Verso.Rendering.Barcodes;

public enum BarcodeFormat { Code128, Code39, Ean13, Itf, Qr }

/// <summary>QR error-correction level: roughly 7%, 15%, 25% and 30% of the symbol can be damaged and still read.</summary>
public enum QrLevel { L, M, Q, H }

/// <summary>
/// An encoded barcode as dark / light modules. A linear code is one row (the renderer stretches it to the height it is given);
/// a QR code is a square. The quiet zone around the symbol is not part of <see cref="Rows"/>.
/// </summary>
public sealed record BarcodeSymbol(IReadOnlyList<bool[]> Rows, string HumanText, bool IsLinear, int QuietModules)
{
    public int Width => Rows[0].Length;
    public int Height => Rows.Count;
}

/// <summary>
/// Encodes text as a barcode (ADR 0060). Only the encoding is done here; <see cref="BarcodeSvg"/> and <see cref="BarcodePng"/> draw it.
/// A value a format can't carry is refused with a message, never encoded as something else.
/// </summary>
public static class BarcodeEncoder
{
    public const int MaxValueChars = 500;

    public static readonly IReadOnlyList<string> FormatNames = ["code128", "code39", "ean13", "itf", "qr"];

    public static bool TryParseFormat(string? name, out BarcodeFormat format)
    {
        var found = name switch
        {
            "code128" => (BarcodeFormat?)BarcodeFormat.Code128,
            "code39" => BarcodeFormat.Code39,
            "ean13" => BarcodeFormat.Ean13,
            "itf" => BarcodeFormat.Itf,
            "qr" => BarcodeFormat.Qr,
            _ => null,
        };
        format = found ?? default;
        return found is not null;
    }

    public static string Name(BarcodeFormat format) => format switch
    {
        BarcodeFormat.Code128 => "code128",
        BarcodeFormat.Code39 => "code39",
        BarcodeFormat.Ean13 => "ean13",
        BarcodeFormat.Itf => "itf",
        _ => "qr",
    };

    public static bool TryEncode(BarcodeFormat format, string value, QrLevel level, out BarcodeSymbol symbol, out string error)
    {
        symbol = null!;
        error = "";
        if (value.Length == 0)
        {
            error = "The value is empty.";
            return false;
        }

        if (value.Length > MaxValueChars)
        {
            error = $"The value is longer than {MaxValueChars} characters.";
            return false;
        }

        var result = format switch
        {
            BarcodeFormat.Code128 => Linear.Code128(value),
            BarcodeFormat.Code39 => Linear.Code39(value),
            BarcodeFormat.Ean13 => Linear.Ean13(value),
            BarcodeFormat.Itf => Linear.Itf(value),
            _ => QrCode.Encode(value, level),
        };
        if (result.Error is not null)
        {
            error = result.Error;
            return false;
        }

        symbol = result.Symbol!;
        return true;
    }

    internal readonly record struct Outcome(BarcodeSymbol? Symbol, string? Error)
    {
        public static Outcome Fail(string error) => new(null, error);
    }
}

/// <summary>Code 128, Code 39, EAN-13 and Interleaved 2 of 5.</summary>
internal static class Linear
{
    private static BarcodeEncoder.Outcome Done(IEnumerable<int> widths, string text, int quiet = 10)
    {
        var modules = new List<bool>();
        var dark = true;
        foreach (var w in widths)
        {
            for (var i = 0; i < w; i++)
            {
                modules.Add(dark);
            }

            dark = !dark;
        }

        return new BarcodeEncoder.Outcome(new BarcodeSymbol([[.. modules]], text, true, quiet), null);
    }

    private static IEnumerable<int> Digits(string widths) => widths.Select(c => c - '0');

    // ---- Code 128 -------------------------------------------------------------------------------------------

    // Bar / space widths of the 106 symbols (6 digits each, starting with a bar), then the stop pattern (7 digits).
    private static readonly string[] Code128Patterns =
    [
        "212222", "222122", "222221", "121223", "121322", "131222", "122213", "122312", "132212", "221213",
        "221312", "231212", "112232", "122132", "122231", "113222", "123122", "123221", "223211", "221132",
        "221231", "213212", "223112", "312131", "311222", "321122", "321221", "312212", "322112", "322211",
        "212123", "212321", "232121", "111323", "131123", "131321", "112313", "132113", "132311", "211313",
        "231113", "231311", "112133", "112331", "132131", "113123", "113321", "133121", "313121", "211331",
        "231131", "213113", "213311", "213131", "311123", "311321", "331121", "312113", "312311", "332111",
        "314111", "221411", "431111", "111224", "111422", "121124", "121421", "141122", "141221", "112214",
        "112412", "122114", "122411", "142112", "142211", "241211", "221114", "413111", "241112", "134111",
        "111242", "121142", "121241", "114212", "124112", "124211", "411212", "421112", "421211", "212141",
        "214121", "412121", "111143", "111341", "131141", "114113", "114311", "411113", "411311", "113141",
        "114131", "311141", "411131", "211412", "211214", "211232",
        "2331112",
    ];

    internal static IReadOnlyList<string> Code128Table => Code128Patterns;

    private const int StartB = 104, StartC = 105, SwitchB = 100, SwitchC = 99, Stop = 106;
    private const int MaxCode128Chars = 80;

    internal static BarcodeEncoder.Outcome Code128(string value)
    {
        foreach (var ch in value)
        {
            if (ch is < ' ' or > '~')
            {
                return BarcodeEncoder.Outcome.Fail("Code 128 here carries printable ASCII only (letters without accents, digits and common symbols).");
            }
        }

        if (value.Length > MaxCode128Chars)
        {
            return BarcodeEncoder.Outcome.Fail($"A Code 128 barcode here holds at most {MaxCode128Chars} characters.");
        }

        var codes = new List<int>();
        var mode = 'N'; // N = nothing yet, B or C
        var i = 0;
        while (i < value.Length)
        {
            var run = 0;
            while (i + run < value.Length && char.IsAsciiDigit(value[i + run]))
            {
                run++;
            }

            if (mode == 'C')
            {
                if (run >= 2)
                {
                    codes.Add(((value[i] - '0') * 10) + (value[i + 1] - '0'));
                    i += 2;
                }
                else
                {
                    codes.Add(SwitchB);
                    mode = 'B';
                }

                continue;
            }

            if (run >= 4 || (i == 0 && run == value.Length && run >= 2 && run % 2 == 0))
            {
                if (run % 2 == 1)
                {
                    if (mode == 'N')
                    {
                        codes.Add(StartB);
                        mode = 'B';
                    }

                    codes.Add(value[i] - ' ');
                    i++;
                }

                if (mode == 'N')
                {
                    codes.Add(StartC);
                }
                else
                {
                    codes.Add(SwitchC);
                }

                mode = 'C';
                continue;
            }

            if (mode == 'N')
            {
                codes.Add(StartB);
                mode = 'B';
            }

            codes.Add(value[i] - ' ');
            i++;
        }

        var sum = codes[0];
        for (var k = 1; k < codes.Count; k++)
        {
            sum += k * codes[k];
        }

        codes.Add(sum % 103);
        codes.Add(Stop);
        return Done(codes.SelectMany(c => Digits(Code128Patterns[c])), value);
    }

    // ---- Code 39 --------------------------------------------------------------------------------------------

    private const string Code39Chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%";

    // Nine elements per character (bar, space, bar, ...): n = narrow, w = wide.
    internal static readonly string[] Code39Patterns =
    [
        "nnnwwnwnn", "wnnwnnnnw", "nnwwnnnnw", "wnwwnnnnn", "nnnwwnnnw", "wnnwwnnnn", "nnwwwnnnn", "nnnwnnwnw", "wnnwnnwnn", "nnwwnnwnn",
        "wnnnnwnnw", "nnwnnwnnw", "wnwnnwnnn", "nnnnwwnnw", "wnnnwwnnn", "nnwnwwnnn", "nnnnnwwnw", "wnnnnwwnn", "nnwnnwwnn", "nnnnwwwnn",
        "wnnnnnnww", "nnwnnnnww", "wnwnnnnwn", "nnnnwnnww", "wnnnwnnwn", "nnwnwnnwn", "nnnnnnwww", "wnnnnnwwn", "nnwnnnwwn", "nnnnwnwwn",
        "wwnnnnnnw", "nwwnnnnnw", "wwwnnnnnn", "nwnnwnnnw", "wwnnwnnnn", "nwwnwnnnn", "nwnnnnwnw", "wwnnnnwnn", "nwwnnnwnn", "nwnwnwnnn",
        "nwnwnnnwn", "nwnnnwnwn", "nnnwnwnwn",
    ];

    internal const string Code39Start = "nwnnwnwnn"; // the * that starts and ends every Code 39 barcode
    private const int MaxCode39Chars = 40;

    internal static BarcodeEncoder.Outcome Code39(string value)
    {
        foreach (var ch in value)
        {
            if (Code39Chars.IndexOf(ch, StringComparison.Ordinal) < 0)
            {
                return BarcodeEncoder.Outcome.Fail("Code 39 carries only capital letters A–Z, digits and - . space $ / + % (lower-case letters are refused so the code never differs from the value).");
            }
        }

        if (value.Length > MaxCode39Chars)
        {
            return BarcodeEncoder.Outcome.Fail($"A Code 39 barcode here holds at most {MaxCode39Chars} characters.");
        }

        var widths = new List<int>();
        void Add(string pattern)
        {
            widths.AddRange(pattern.Select(c => c == 'w' ? 3 : 1));
        }

        Add(Code39Start);
        foreach (var ch in value)
        {
            widths.Add(1); // narrow gap between characters
            Add(Code39Patterns[Code39Chars.IndexOf(ch, StringComparison.Ordinal)]);
        }

        widths.Add(1);
        Add(Code39Start);
        return Done(widths, value);
    }

    // ---- EAN-13 ---------------------------------------------------------------------------------------------

    private static readonly string[] EanL = ["0001101", "0011001", "0010011", "0111101", "0100011", "0110001", "0101111", "0111011", "0110111", "0001011"];
    private static readonly string[] EanParity = ["LLLLLL", "LLGLGG", "LLGGLG", "LLGGGL", "LGLLGG", "LGGLLG", "LGGGLL", "LGLGLG", "LGLGGL", "LGGLGL"];

    private static string EanR(int d) => new([.. EanL[d].Select(c => c == '0' ? '1' : '0')]);

    private static string EanG(int d) => new([.. EanR(d).Reverse()]);

    internal static int EanCheckDigit(string twelve)
    {
        var sum = 0;
        for (var i = 0; i < 12; i++)
        {
            sum += (twelve[i] - '0') * (i % 2 == 0 ? 1 : 3);
        }

        return (10 - (sum % 10)) % 10;
    }

    internal static BarcodeEncoder.Outcome Ean13(string value)
    {
        if (!value.All(char.IsAsciiDigit) || value.Length is not (12 or 13))
        {
            return BarcodeEncoder.Outcome.Fail("EAN-13 needs 12 digits (the check digit is added) or 13 digits (the check digit is verified).");
        }

        var check = EanCheckDigit(value);
        if (value.Length == 13 && value[12] - '0' != check)
        {
            return BarcodeEncoder.Outcome.Fail($"The EAN-13 check digit is wrong (it should be {check}).");
        }

        var digits = value[..12] + (char)('0' + check);
        var bits = new StringBuilder("101");
        var parity = EanParity[digits[0] - '0'];
        for (var i = 1; i <= 6; i++)
        {
            var d = digits[i] - '0';
            bits.Append(parity[i - 1] == 'L' ? EanL[d] : EanG(d));
        }

        bits.Append("01010");
        for (var i = 7; i <= 12; i++)
        {
            bits.Append(EanR(digits[i] - '0'));
        }

        bits.Append("101");
        return new BarcodeEncoder.Outcome(new BarcodeSymbol([[.. bits.ToString().Select(c => c == '1')]], digits, true, 11), null);
    }

    // ---- Interleaved 2 of 5 ---------------------------------------------------------------------------------

    internal static readonly string[] ItfPatterns = ["nnwwn", "wnnnw", "nwnnw", "wwnnn", "nnwnw", "wnwnn", "nwwnn", "nnnww", "wnnwn", "nwnwn"];
    private const int MaxItfDigits = 40;

    internal static BarcodeEncoder.Outcome Itf(string value)
    {
        if (!value.All(char.IsAsciiDigit))
        {
            return BarcodeEncoder.Outcome.Fail("Interleaved 2 of 5 carries digits only.");
        }

        if (value.Length % 2 != 0)
        {
            return BarcodeEncoder.Outcome.Fail("Interleaved 2 of 5 needs an even number of digits.");
        }

        if (value.Length > MaxItfDigits)
        {
            return BarcodeEncoder.Outcome.Fail($"An Interleaved 2 of 5 barcode here holds at most {MaxItfDigits} digits.");
        }

        var widths = new List<int> { 1, 1, 1, 1 };
        for (var i = 0; i < value.Length; i += 2)
        {
            var bars = ItfPatterns[value[i] - '0'];
            var spaces = ItfPatterns[value[i + 1] - '0'];
            for (var k = 0; k < 5; k++)
            {
                widths.Add(bars[k] == 'w' ? 3 : 1);
                widths.Add(spaces[k] == 'w' ? 3 : 1);
            }
        }

        widths.AddRange([3, 1, 1]);
        return Done(widths, value);
    }
}
