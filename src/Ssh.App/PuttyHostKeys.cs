using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// The host keys PuTTY trusts, from <c>HKCU\Software\SimonTatham\PuTTY\SshHostKeys</c> (PLAN.md 2.1): a hint beside
/// the question about an unknown key, never an answer to it. Only read, and its text is never shown.
/// </summary>
public static class PuttyHostKeys
{
    /// <summary>The key under HKCU to read; <c>SSH_PUTTY_HOST_KEYS</c> replaces it for tests.</summary>
    private static string ConfiguredKey =>
        Environment.GetEnvironmentVariable("SSH_PUTTY_HOST_KEYS") is { Length: > 0 } key ? key : @"Software\SimonTatham\PuTTY\SshHostKeys";

    /// <summary>True: PuTTY has this very key for the host. False: another one of its type. Null: nothing to say.</summary>
    public static bool? Has(string host, int port, string keyType, byte[] blob) =>
        Read(host, port, [KnownHosts.NormalizeKeyType(keyType)]) is [var (type, entry)] ? IsSame(type, entry, blob) : null;

    /// <summary>The types PuTTY has for the host, named as <see cref="KnownHosts.KnownTypes"/> does, by its rule for a short RSA key.</summary>
    public static IReadOnlySet<string> KnownTypes(string host, int port, int minRsaBits) =>
        Read(host, port, AllowList.HostKey.Select(KnownHosts.NormalizeKeyType).Distinct())
            .Where(stored => Numbers(stored.Type, stored.Entry) is var (_, second) &&
                             (stored.Type != "ssh-rsa" ||
                              BigInteger.Parse("0" + second, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture).GetBitLength() >= minRsaBits))
            .Select(stored => stored.Type)
            .ToHashSet(StringComparer.Ordinal);

    private static List<(string Type, string Entry)> Read(string host, int port, IEnumerable<string> types)
    {
        var read = new List<(string Type, string Entry)>();
        if (!Ascii.IsValid(host))
        {
            return read; // PuTTY's name for it is in Windows' code page
        }

        try
        {
            using RegistryKey? store = Registry.CurrentUser.OpenSubKey(ConfiguredKey, writable: false);
            foreach (string type in types)
            {
                if (store?.GetValue(ValueName(type, host, port)) is string entry)
                {
                    read.Add((type, entry));
                }
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Not to be read: as if PuTTY were not there.
        }

        return read;
    }

    /// <summary><c>rsa2@22:db.lan</c>, the host with PuTTY's <c>%XX</c> escapes.</summary>
    private static string ValueName(string type, string host, int port)
    {
        var name = new StringBuilder();
        _ = name.Append(CultureInfo.InvariantCulture, $"{(type == "ssh-rsa" ? "rsa2" : type)}@{port}:");
        for (int i = 0; i < host.Length; i++)
        {
            char c = host[i];
            _ = c is <= ' ' or > '~' or '\\' or '*' or '?' or '%' || (c == '.' && i == 0)
                ? name.Append(CultureInfo.InvariantCulture, $"%{(int)c:X2}")
                : name.Append(c);
        }

        return name.ToString();
    }

    /// <summary>
    /// Whether PuTTY's <paramref name="entry"/> is the server's key: its numbers are written as PuTTY writes them and compared as
    /// text. Null when the entry or the key makes no sense.
    /// </summary>
    internal static bool? IsSame(string type, string entry, byte[] blob)
    {
        if (Numbers(type, entry) is not var (first, second))
        {
            return null;
        }

        try
        {
            int position = 0;
            if (Encoding.ASCII.GetString(AgentKeyring.ReadBytes(blob, ref position)) != type)
            {
                return null;
            }

            byte[] a = AgentKeyring.ReadBytes(blob, ref position);
            if (type == "ssh-ed25519")
            {
                // y, the lowest byte first, and in the top bit whether x is odd: with y that says which x it is.
                if (a.Length != 32 || position != blob.Length)
                {
                    return null;
                }

                bool odd = a[31] >= 0x80;
                a[31] &= 0x7f;
                Array.Reverse(a);
                return Hex(a) == second && odd == (first[^1] is '1' or '3' or '5' or '7' or '9' or 'b' or 'd' or 'f');
            }

            byte[] b = AgentKeyring.ReadBytes(blob, ref position);
            if (position != blob.Length)
            {
                return null;
            }

            if (type == "ssh-rsa")
            {
                // A number with its top bit set is a negative one.
                return a is [< 0x80, ..] && b is [< 0x80, ..] ? Hex(a) == first && Hex(b) == second : null;
            }

            // The curve's name, then 4, x and y.
            int size = type switch { "ecdsa-sha2-nistp256" => 32, "ecdsa-sha2-nistp384" => 48, "ecdsa-sha2-nistp521" => 66, _ => 0 };
            return size > 0 && "ecdsa-sha2-" + Encoding.ASCII.GetString(a) == type && b.Length == 1 + (2 * size) && b[0] == 4
                ? Hex(b.AsSpan(1, size)) == first && Hex(b.AsSpan(1 + size)) == second
                : null;
        }
        catch (SshConnectException)
        {
            return null;
        }
    }

    /// <summary>
    /// An entry's two numbers without their <c>0x</c>: <c>0x25,0xd8…</c>, an ECDSA key's after the curve's name. Null when it is
    /// not written as PuTTY does.
    /// </summary>
    private static (string First, string Second)? Numbers(string type, string entry)
    {
        const string ecdsa = "ecdsa-sha2-";
        string curve = type.StartsWith(ecdsa, StringComparison.Ordinal) ? type[ecdsa.Length..] + "," : string.Empty;
        return entry.StartsWith(curve, StringComparison.Ordinal) &&
               entry[curve.Length..].Split(',') is [var first, var second] && IsNumber(first) && IsNumber(second)
            ? (first[2..], second[2..])
            : null;
    }

    private static bool IsNumber(string text) =>
        text.StartsWith("0x", StringComparison.Ordinal) && text.Length > 2 && text[2] != '0' && text.Skip(2).All(char.IsAsciiHexDigitLower);

    private static string Hex(ReadOnlySpan<byte> number) => Convert.ToHexStringLower(number).TrimStart('0');
}
