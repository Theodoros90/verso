using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Ingestion;

/// <summary>
/// A <c>.txt</c>, <c>.dat</c> or <c>.edi</c> file, such as a fixed-width file from a legacy or banking system (ADR 0069) or an EDIFACT file (ADR 0100). Its content is passed on
/// untrimmed (a fixed-width line may start or end with spaces) for a Parse step, with a marker saying how it was sent:
/// <list type="bullet">
/// <item><c>{ "content": "&lt;text&gt;", "contentEncoding": "utf-8" }</c> when the bytes are valid UTF-8 (the text gives back the exact bytes);</item>
/// <item><c>{ "content": "&lt;base64&gt;", "contentEncoding": "base64" }</c> otherwise, so a Parse step reads the bytes in the file's code page.</item>
/// </list>
/// </summary>
public static class FlatTextFile
{
    public const string EncodingField = "contentEncoding";
    public const string Utf8 = "utf-8";
    public const string Base64 = "base64";

    public static readonly IReadOnlyList<string> Extensions = [".txt", ".dat", ".edi"];

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    public static bool IsFlatName(string fileName) =>
        Extensions.Any(e => (fileName ?? "").EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>The run's data fields for the file, or null when it holds nothing but blank space.</summary>
    public static JsonObject? Fields(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(Utf8Bom))
        {
            content = content[Utf8Bom.Length..];
        }

        if (IsBlank(content))
        {
            return null;
        }

        return Utf8Validator(content)
            ? new JsonObject { ["content"] = Encoding.UTF8.GetString(content), [EncodingField] = Utf8 }
            : new JsonObject { ["content"] = Convert.ToBase64String(content), [EncodingField] = Base64 };
    }

    /// <summary>The fields as a JSON document, or null when the file is blank.</summary>
    public static JsonDocument? Data(ReadOnlySpan<byte> content) =>
        Fields(content) is { } fields ? JsonDocument.Parse(fields.ToJsonString()) : null;

    private static bool Utf8Validator(ReadOnlySpan<byte> content) => System.Text.Unicode.Utf8.IsValid(content);

    /// <summary>Spaces, tabs, line breaks and end-of-file marks only. Checked on bytes, so it holds in any single-byte code page but EBCDIC, whose space is 0x40 and is therefore never blank here.</summary>
    private static bool IsBlank(ReadOnlySpan<byte> content)
    {
        foreach (var b in content)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0x1A))
            {
                return false;
            }
        }

        return true;
    }
}
