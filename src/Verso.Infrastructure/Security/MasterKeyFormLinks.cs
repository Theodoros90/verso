using System.Security.Cryptography;
using System.Text;
using Verso.Application.Forms;

namespace Verso.Infrastructure.Security;

/// <summary>
/// Customer form link keys derived from <c>Secrets:MasterKey</c> (ADR 0071): HKDF-SHA256 with the labels <c>verso-form-link-v1</c> (link tokens) and
/// <c>verso-form-challenge-v1</c> (challenge tags), so the key that encrypts stored secrets is never used directly. Read as
/// <see cref="MasterKeyPdfPasswords"/> reads it: base64, exactly 32 bytes, else not configured.
/// </summary>
public sealed class MasterKeyFormLinks : IFormLinkKeys
{
    private readonly byte[]? _linkKey;
    private readonly byte[]? _challengeKey;

    public MasterKeyFormLinks(string? masterKeyBase64)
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
                _linkKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, salt: [], info: "verso-form-link-v1"u8.ToArray());
                _challengeKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, salt: [], info: "verso-form-challenge-v1"u8.ToArray());
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch (FormatException)
        {
            // Not base64: treated as not configured.
        }
    }

    public bool IsConfigured => _linkKey is not null;

    public string Token(Guid requestId) =>
        FormLinks.Base64Url(HMACSHA256.HashData(_linkKey ?? throw NotConfigured(), requestId.ToByteArray()));

    public string Tag(string text) =>
        FormLinks.Base64Url(HMACSHA256.HashData(_challengeKey ?? throw NotConfigured(), Encoding.UTF8.GetBytes(text)));

    private static InvalidOperationException NotConfigured() => new("Secrets:MasterKey is not configured.");
}
