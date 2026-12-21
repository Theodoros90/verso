using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>The Protect PDF step (ADR 0056). This part derives the passwords Verso generates; they are never logged or put in a message.</summary>
public static partial class ProtectPdfStep
{
    public const string Generated = "generated";
    public const string FromData = "data";
    public const string DefaultResultName = "protection";
    public const string Success = "success";
    public const string Failed = "failed";
    public const int MinLength = 8;
    public const int MaxLength = 32;
    public const int DefaultLength = 12;
    public const int MinDataLength = 4;
    public const int MaxDataLength = 128;
    public const int MaxBytes = 50 * 1024 * 1024;

    private static string Str(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    /// <summary>Where the password comes from: <c>generated</c> unless the step says <c>data</c>.</summary>
    public static string Mode(JsonElement config) => Str(config, "password") == FromData ? FromData : Generated;

    /// <summary>The generated password's length, 8 to 32 (default 12).</summary>
    public static int Length(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("length", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? Math.Clamp(n, MinLength, MaxLength)
            : DefaultLength;

    /// <summary>The name under which the generated password is put in the data (default <c>protection</c>).</summary>
    public static string ResultName(JsonElement config) => Str(config, "resultName").Trim() is { Length: > 0 } name ? name : DefaultResultName;

    public static bool AllowPrint(JsonElement config) => Flag(config, "allowPrint", true);

    public static bool AllowCopy(JsonElement config) => Flag(config, "allowCopy", false);

    private static bool Flag(JsonElement config, string name, bool fallback) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    public static string Text(JsonElement config, string name) => Str(config, name).Trim();

    /// <summary>Null when the template holds a <c>{{field}}</c>; a fixed password would sit in the definition and the publish audit.</summary>
    public static string? ValidateTemplate(string template) =>
        HasField(template)
            ? null
            : "Build the password from at least one field, such as {{customer.birthDate}}. A fixed password typed here would be kept in the workflow and its audit.";

    private static bool HasField(string template)
    {
        var open = template.IndexOf("{{", StringComparison.Ordinal);
        return open >= 0 && template.IndexOf("}}", open + 2, StringComparison.Ordinal) > open + 2;
    }

    /// <summary>The data paths of the template's <c>{{field}}</c> and <c>{{field | filter}}</c> pieces, without the filters.</summary>
    public static IReadOnlySet<string> FieldPaths(string template) =>
        FieldToken().Matches(template).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    [System.Text.RegularExpressions.GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\s*(?:\|[^}]*)?\}\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex FieldToken();

    /// <summary>
    /// The password built from the template and the run data. A failure gives a code and a message that name paths, never values.
    /// </summary>
    public static (string? Password, string? Code, string? Message) ResolveDataPassword(JsonElement config, JsonElement data, Rendering.Binding.FormatOptions formats)
    {
        var pattern = Rendering.Binding.PatternText.Resolve(Text(config, "passwordTemplate"), data, formats);
        if (pattern.Missing.Count > 0)
        {
            return (null, "protect.password_missing", $"The data has no value for: {string.Join(", ", pattern.Missing)}.");
        }

        var password = pattern.Text;
        if (password.Length < MinDataLength || password.Length > MaxDataLength)
        {
            return (null, "protect.password_length", $"The password must be {MinDataLength} to {MaxDataLength} characters long.");
        }

        if (password.Any(char.IsControl))
        {
            return (null, "protect.password_invalid", "The password contains a control character.");
        }

        return (password, null, null);
    }

    /// <summary>57 characters without the look-alikes 0 O 1 l I.</summary>
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    /// <summary>
    /// HMAC-SHA256 of <c>executionId|nodeId|iteration</c> (then <c>|counter</c> for more bytes); each byte under 228 (4 x 57) picks a character, the others are skipped so no character is likelier.
    /// </summary>
    public static string DerivePassword(ReadOnlySpan<byte> subkey, Guid executionId, string nodeId, int iteration, int length)
    {
        if (length is < MinLength or > MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(length), $"The length must be {MinLength} to {MaxLength}.");
        }

        var key = subkey.ToArray();
        var sb = new StringBuilder(length);
        for (var counter = 0; sb.Length < length; counter++)
        {
            var text = counter == 0 ? $"{executionId:N}|{nodeId}|{iteration}" : $"{executionId:N}|{nodeId}|{iteration}|{counter}";
            foreach (var b in HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)))
            {
                if (b < 228)
                {
                    sb.Append(Alphabet[b % Alphabet.Length]);
                    if (sb.Length == length)
                    {
                        break;
                    }
                }
            }
        }

        CryptographicOperations.ZeroMemory(key);
        return sb.ToString();
    }

    /// <summary>The first 16 lowercase hex characters of an HMAC of a fixed label: identifies the key without revealing it.</summary>
    public static string KeyIdOf(ReadOnlySpan<byte> subkey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(subkey, "verso-pdf-password-key-id"u8))[..16];
}
