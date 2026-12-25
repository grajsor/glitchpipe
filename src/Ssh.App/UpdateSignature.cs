using System.IO;
using System.Security.Cryptography;

namespace Ssh.App;

/// <summary>Verifies a release exe against its base64 signature and the public keys that may have made it (PLAN.md Updates).</summary>
public static class UpdateSignature
{
    /// <summary>
    /// True only when <paramref name="signatureBase64"/> is a DER ECDSA signature
    /// over the SHA-256 of <paramref name="exePath"/> made by one of
    /// <paramref name="publicKeys"/>; false for no key, a malformed
    /// signature or key, a missing file or a mismatch.
    /// </summary>
    public static bool Verify(string exePath, string signatureBase64, params IReadOnlyList<string> publicKeys)
    {
        try
        {
            using FileStream stream = new(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return VerifyHash(SHA256.HashData(stream), signatureBase64, publicKeys);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// True only when <paramref name="signatureBase64"/> is a DER ECDSA signature
    /// over <paramref name="sha256"/> made by one of <paramref name="publicKeys"/>;
    /// false (never throws) for an empty or malformed key or signature, or a mismatch.
    /// </summary>
    public static bool VerifyHash(ReadOnlySpan<byte> sha256, string signatureBase64, params IReadOnlyList<string> publicKeys)
    {
        ArgumentNullException.ThrowIfNull(publicKeys);
        foreach (string publicKey in publicKeys)
        {
            if (MadeBy(sha256, signatureBase64, publicKey))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MadeBy(ReadOnlySpan<byte> sha256, string signatureBase64, string publicKeyBase64)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(publicKeyBase64) || string.IsNullOrWhiteSpace(signatureBase64))
            {
                return false;
            }

            byte[] publicKey = Convert.FromBase64String(publicKeyBase64.Trim());
            byte[] signature = Convert.FromBase64String(signatureBase64.Trim());
            using ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
            return ecdsa.VerifyHash(sha256, signature, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException
            or CryptographicException
            or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }
}
