using System.Security.Cryptography;
using Verso.Application.Executions;

namespace Verso.Infrastructure.Security;

/// <summary>
/// PDF passwords derived from <c>Secrets:MasterKey</c> (ADR 0056): the subkey is HKDF-SHA256 of the master key with its own label, so the key that
/// encrypts stored secrets is never used directly. Read like <see cref="AesGcmSecretProtector"/> reads it: base64, exactly 32 bytes, else not configured.
/// </summary>
public sealed class MasterKeyPdfPasswords : IPdfPasswords
{
    private readonly byte[]? _subkey;

    public MasterKeyPdfPasswords(string? masterKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(masterKeyBase64))
        {
            return;
        }

        try
        {
            var key = Convert.FromBase64String(masterKeyBase64.Trim());
            if (key.Length == 32)
            {
                _subkey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, salt: [], info: "verso-pdf-password-v1"u8.ToArray());
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch (FormatException)
        {
            // Not base64: treated as not configured.
        }
    }

    public bool IsConfigured => _subkey is not null;

    public string KeyId => _subkey is null ? throw NotConfigured() : ProtectPdfStep.KeyIdOf(_subkey);

    public string Derive(Guid executionId, string nodeId, int iteration, int length) =>
        _subkey is null ? throw NotConfigured() : ProtectPdfStep.DerivePassword(_subkey, executionId, nodeId, iteration, length);

    private static InvalidOperationException NotConfigured() => new("Secrets:MasterKey is not configured.");
}
