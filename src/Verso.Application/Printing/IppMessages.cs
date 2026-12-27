using System.Buffers.Binary;
using System.Text;

namespace Verso.Application.Printing;

/// <summary>An answer that is not valid IPP, or larger than Verso accepts.</summary>
public sealed class IppFormatException(string message) : Exception(message);

/// <summary>The operations Verso uses (RFC 8011).</summary>
public enum IppOperation : ushort
{
    PrintJob = 0x0002,
    ValidateJob = 0x0004,
    GetJobAttributes = 0x0009,
    GetPrinterAttributes = 0x000B,
}

/// <summary>
/// Writes one IPP request (RFC 8010): the header, attribute groups and, for Print-Job, the document after them. Only what the four operations need: single
/// and repeated values, and collections for the paper and tray.
/// </summary>
public sealed class IppRequestWriter
{
    private const byte OperationGroup = 0x01, JobGroup = 0x02, EndOfAttributes = 0x03;
    private const byte Integer = 0x21, Boolean = 0x22, BeginCollection = 0x34, EndCollection = 0x37, Name = 0x42, Keyword = 0x44, UriTag = 0x45, Charset = 0x47, Language = 0x48, MimeType = 0x49, MemberName = 0x4A;

    private readonly List<byte> _bytes = [];

    public IppRequestWriter(IppOperation operation, int requestId, string printerUri)
    {
        _bytes.AddRange([1, 1]); // IPP/1.1: every printer must accept it
        Short((ushort)operation);
        Int(requestId);
        _bytes.Add(OperationGroup);
        Attribute(Charset, "attributes-charset", "utf-8"); // these three first, in this order (RFC 8011, 4.1.4)
        Attribute(Language, "attributes-natural-language", "en");
        Attribute(UriTag, "printer-uri", printerUri);
    }

    public void AddName(string name, string value) => Attribute(Name, name, value);

    public void AddMimeType(string name, string value) => Attribute(MimeType, name, value);

    public void AddKeywords(string name, params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        for (var i = 0; i < values.Length; i++)
        {
            Attribute(Keyword, i == 0 ? name : "", values[i]); // a further value has an empty name
        }
    }

    public void AddInteger(string name, int value) => Attribute(Integer, name, BigEndian(value));

    public void AddBoolean(string name, bool value) => Attribute(Boolean, name, [value ? (byte)1 : (byte)0]);

    /// <summary>Everything added after this describes the job, not the request.</summary>
    public void BeginJobAttributes() => _bytes.Add(JobGroup);

    /// <summary><c>media-col</c>: the paper by size (hundredths of a millimetre) and / or the tray.</summary>
    public void AddMediaCollection((int Width, int Height)? size, string? source)
    {
        Attribute(BeginCollection, "media-col", []);
        if (size is { } s)
        {
            Attribute(MemberName, "", "media-size");
            Attribute(BeginCollection, "", []);
            Attribute(MemberName, "", "x-dimension");
            Attribute(Integer, "", BigEndian(s.Width));
            Attribute(MemberName, "", "y-dimension");
            Attribute(Integer, "", BigEndian(s.Height));
            Attribute(EndCollection, "", []);
        }

        if (source is not null)
        {
            Attribute(MemberName, "", "media-source");
            Attribute(Keyword, "", source);
        }

        Attribute(EndCollection, "", []);
    }

    /// <summary>The finished request, with <paramref name="document"/> after the attributes.</summary>
    public byte[] ToArray(ReadOnlySpan<byte> document = default)
    {
        _bytes.Add(EndOfAttributes);
        _bytes.AddRange(document);
        return _bytes.ToArray();
    }

    private void Attribute(byte tag, string name, string value) => Attribute(tag, name, Encoding.UTF8.GetBytes(value));

    private void Attribute(byte tag, string name, byte[] value)
    {
        _bytes.Add(tag);
        var nameBytes = Encoding.ASCII.GetBytes(name);
        Short((ushort)nameBytes.Length);
        _bytes.AddRange(nameBytes);
        Short(checked((ushort)value.Length));
        _bytes.AddRange(value);
    }

    private void Short(ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, value);
        _bytes.AddRange(b);
    }

    private void Int(int value) => _bytes.AddRange(BigEndian(value));

    private static byte[] BigEndian(int value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        return b;
    }
}

/// <summary>
/// One IPP answer. The printer is not trusted: the size, the number of attributes and values and the nesting are limited, and anything else throws
/// <see cref="IppFormatException"/>. Collections are skipped (nothing Verso reads is inside one).
/// </summary>
public sealed class IppResponse
{
    public const int MaxBytes = 256 * 1024;
    public const int MaxValues = 10_000;
    public const int MaxDepth = 8;

    private readonly Dictionary<string, List<object>> _values = new(StringComparer.Ordinal);

    private IppResponse(ushort status, int requestId)
    {
        Status = status;
        RequestId = requestId;
    }

    public ushort Status { get; }
    public int RequestId { get; }

    /// <summary>0x0000 to 0x00FF: the printer did what was asked.</summary>
    public bool IsSuccess => Status < 0x0100;

    /// <summary>Text, keyword, URI and MIME type values of an attribute; empty when it is absent.</summary>
    public IReadOnlyList<string> Strings(string name) => _values.TryGetValue(name, out var v) ? [.. v.OfType<string>()] : [];

    public int? Number(string name) => _values.TryGetValue(name, out var v) ? v.OfType<int>().Select(i => (int?)i).FirstOrDefault() : null;

    public bool? Flag(string name) => _values.TryGetValue(name, out var v) ? v.OfType<bool>().Select(b => (bool?)b).FirstOrDefault() : null;

    /// <summary>The largest number an integer or range attribute allows, such as <c>copies-supported</c> 1-99.</summary>
    public int? Largest(string name) =>
        _values.TryGetValue(name, out var v) ? v.Select(x => x switch { int i => (int?)i, ValueTuple<int, int> r => r.Item2, _ => null }).Max() : null;

    public static IppResponse Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaxBytes)
        {
            throw new IppFormatException("The answer is too large.");
        }

        var at = 0;
        ReadOnlySpan<byte> Take(int count)
        {
            if (count > bytes.Length - at)
            {
                throw new IppFormatException("The answer ends too early.");
            }

            var slice = bytes.AsSpan(at, count);
            at += count;
            return slice;
        }

        var version = Take(2);
        if (version[0] is not (1 or 2))
        {
            throw new IppFormatException("The answer is not IPP 1 or 2.");
        }

        var response = new IppResponse(BinaryPrimitives.ReadUInt16BigEndian(Take(2)), BinaryPrimitives.ReadInt32BigEndian(Take(4)));
        List<object>? current = null;
        var depth = 0;
        var count = 0;
        while (true)
        {
            var tag = Take(1)[0];
            if (tag == 0x03)
            {
                return depth == 0 ? response : throw new IppFormatException("A collection is not closed.");
            }

            if (tag < 0x10)
            {
                if (depth > 0)
                {
                    throw new IppFormatException("A collection is not closed.");
                }

                current = null; // a new group
                continue;
            }

            if (++count > MaxValues)
            {
                throw new IppFormatException("The answer has too many values.");
            }

            var name = Encoding.ASCII.GetString(Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))));
            var value = Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2)));
            if (depth == 0 && name.Length > 0)
            {
                // The first group that names an attribute wins; a second group (another printer or job) can't change it.
                current = [];
                response._values.TryAdd(name, current);
            }

            if (tag == 0x34)
            {
                if (++depth > MaxDepth)
                {
                    throw new IppFormatException("Collections are nested too deeply.");
                }

                continue;
            }

            if (tag == 0x37)
            {
                if (--depth < 0)
                {
                    throw new IppFormatException("A collection ends that never began.");
                }

                continue;
            }

            if (depth > 0)
            {
                continue;
            }

            if (current is null)
            {
                throw new IppFormatException("A value has no attribute.");
            }

            if (Read(tag, value) is { } read)
            {
                current.Add(read);
            }
        }
    }

    private static object? Read(byte tag, ReadOnlySpan<byte> value)
    {
        switch (tag)
        {
            case 0x21 or 0x23: // integer, enum
                return value.Length == 4 ? BinaryPrimitives.ReadInt32BigEndian(value) : throw new IppFormatException("A number has the wrong length.");
            case 0x22:
                return value.Length == 1 ? value[0] != 0 : throw new IppFormatException("A yes/no value has the wrong length.");
            case 0x33: // rangeOfInteger
                return value.Length == 8 ? (BinaryPrimitives.ReadInt32BigEndian(value), BinaryPrimitives.ReadInt32BigEndian(value[4..])) : throw new IppFormatException("A range has the wrong length.");
            case >= 0x41 and <= 0x49:
                return Encoding.UTF8.GetString(value);
            default:
                return null; // 'unknown', dates, resolutions and texts with a language: nothing Verso reads
        }
    }
}
