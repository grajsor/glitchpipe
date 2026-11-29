using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Ssh.Tests;

/// <summary>RFC 6238 TOTP (SHA-1, 30 s steps, 6 digits) for the fixture's second prompt.</summary>
public static class Totp
{
    public static string Code(byte[] secret, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(secret);
        byte[] message = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, at.ToUnixTimeSeconds() / 30);
#pragma warning disable CA5350 // RFC 6238 fixes SHA-1 for these vectors.
        using var hmac = new HMACSHA1(secret);
#pragma warning restore CA5350
        byte[] hash = hmac.ComputeHash(message);
        int offset = hash[^1] & 0x0f;
        int binary = ((hash[offset] & 0x7f) << 24) |
            ((hash[offset + 1] & 0xff) << 16) |
            ((hash[offset + 2] & 0xff) << 8) |
            (hash[offset + 3] & 0xff);
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static byte[] Base32(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        int bits = 0;
        int value = 0;
        var bytes = new List<byte>();
        foreach (char character in text.Trim().TrimEnd('=').ToUpperInvariant())
        {
            int index = alphabet.IndexOf(character, StringComparison.Ordinal);
            if (index < 0)
            {
                throw new FormatException("not base32");
            }

            value = (value << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(value >> bits));
                value &= (1 << bits) - 1;
            }
        }

        return [.. bytes];
    }

    public static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
}
