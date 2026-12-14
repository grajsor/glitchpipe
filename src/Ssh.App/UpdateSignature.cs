using System.IO;
using System.Security.Cryptography;

namespace Ssh.App;

/// <summary>Verifies a release exe against its base64 signature and public key (PLAN.md Updates).</summary>
public static class UpdateSignature
{
    /// <summary>
    /// True only when <paramref name="signatureBase64"/> is a DER ECDSA signature
    /// over the SHA-256 of <paramref name="exePath"/> made by
    /// <paramref name="publicKeyBase64"/>; false for an empty key, a malformed
    /// signature or key, a missing file or a mismatch.
    /// </summary>
    public static bool Verify(string exePath, string signatureBase64, string publicKeyBase64)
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
            byte[] hash = SHA256.HashData(File.ReadAllBytes(exePath));
            return ecdsa.VerifyHash(hash, signature, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException
            or CryptographicException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }
}
