using System.Security.Cryptography;
using System.Text;

namespace Verso.Application.Executions;

/// <summary>The Protect PDF step (ADR 0056). This part derives the passwords Verso generates; they are never logged or put in a message.</summary>
public static class ProtectPdfStep
{
    /// <summary>57 characters without the look-alikes 0 O 1 l I.</summary>
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    /// <summary>
    /// HMAC-SHA256 of <c>executionId|nodeId|iteration</c> (then <c>|counter</c> for more bytes); each byte under 228 (4 x 57) picks a character, the others are skipped so no character is likelier.
    /// </summary>
    public static string DerivePassword(ReadOnlySpan<byte> subkey, Guid executionId, string nodeId, int iteration, int length)
    {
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
