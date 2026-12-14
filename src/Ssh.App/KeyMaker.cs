using System.Buffers.Binary;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Renci.SshNet.Security.Cryptography;

namespace Ssh.App;

/// <summary>
/// Makes an ed25519 key in OpenSSH's own format, as <c>ssh-keygen -t ed25519</c>
/// does, in the app: no passphrase is ever on a command line (PLAN.md 2.3,
/// New key…). With a passphrase the private part is <c>aes256-ctr</c> under
/// <c>bcrypt</c> (SSH.NET's, public since fkshh.20) with 16 rounds.
/// </summary>
public static class KeyMaker
{
    /// <summary>bcrypt's rounds, ssh-keygen's default.</summary>
    public const int Rounds = 16;

    private const string KeyType = "ssh-ed25519";

    /// <summary>
    /// The first free name in <paramref name="folder"/>: <c>id_ed25519</c>, then
    /// <c>id_ed25519_2</c>, <c>_3</c>… (a name is taken when the key or its
    /// <c>.pub</c> exists).
    /// </summary>
    public static string FreeName(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        for (int number = 1; ; number++)
        {
            string name = number == 1 ? "id_ed25519" : $"id_ed25519_{number}";
            string path = Path.Combine(folder, name);
            if (!File.Exists(path) && !File.Exists(path + ".pub"))
            {
                return name;
            }
        }
    }

    /// <summary>Why <paramref name="name"/> cannot be a key file's name in the folder, or null.</summary>
    public static string? Refusal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            return "enter a name";
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed.Contains('/') || trimmed.Contains('\\') ||
            trimmed is "." or "..")
        {
            return "a name, not a path";
        }

        return trimmed.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? "the name ends in .pub" : null;
    }

    /// <summary>
    /// Writes a new key and its <c>.pub</c> to <paramref name="path"/>: the key
    /// file readable by the Windows user alone, neither file written over
    /// (<see cref="IOException"/> when one exists). Returns the public line.
    /// </summary>
    public static string Write(string path, string? passphrase, string comment)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(comment);
        if (File.Exists(path) || File.Exists(path + ".pub"))
        {
            throw new IOException($"{Path.GetFileName(path)} exists");
        }

        (string privateText, string publicLine) = Make(passphrase, comment);
        var info = new FileInfo(path);
        using (FileStream stream = info.Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, OwnerOnly()))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(privateText);
        }

        try
        {
            using var pub = new FileStream(path + ".pub", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(pub, new UTF8Encoding(false));
            writer.Write(publicLine + "\n");
        }
        catch
        {
            // A key without its .pub is not left behind.
            File.Delete(path);
            throw;
        }

        return publicLine;
    }

    /// <summary>The key file's text and its public line (<c>ssh-ed25519 AAAA… comment</c>).</summary>
    public static (string PrivateText, string PublicLine) Make(string? passphrase, string comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        byte[] publicKey = new byte[32];
        Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.GeneratePublicKey(seed, 0, publicKey, 0);

        var publicBlob = new MemoryStream();
        PutString(publicBlob, Encoding.ASCII.GetBytes(KeyType));
        PutString(publicBlob, publicKey);
        byte[] publicBytes = publicBlob.ToArray();

        bool encrypted = !string.IsNullOrEmpty(passphrase);
        int blockSize = encrypted ? 16 : 8;
        var secret = new MemoryStream();
        uint check = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        PutUInt32(secret, check);
        PutUInt32(secret, check);
        PutString(secret, Encoding.ASCII.GetBytes(KeyType));
        PutString(secret, publicKey);
        PutString(secret, [.. seed, .. publicKey]);
        PutString(secret, Encoding.UTF8.GetBytes(comment));
        for (byte pad = 1; secret.Length % blockSize != 0; pad++)
        {
            secret.WriteByte(pad);
        }

        byte[] secretBytes = secret.ToArray();
        byte[] kdfOptions = [];
        if (encrypted)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            var options = new MemoryStream();
            PutString(options, salt);
            PutUInt32(options, Rounds);
            kdfOptions = options.ToArray();

            byte[] keyAndIv = new byte[48];
            new BCrypt().Pbkdf(Encoding.UTF8.GetBytes(passphrase!), salt, Rounds, keyAndIv);
            secretBytes = AesCtr(keyAndIv[..32], keyAndIv[32..], secretBytes);
            CryptographicOperations.ZeroMemory(keyAndIv);
        }

        var whole = new MemoryStream();
        whole.Write("openssh-key-v1\0"u8);
        PutString(whole, Encoding.ASCII.GetBytes(encrypted ? "aes256-ctr" : "none"));
        PutString(whole, Encoding.ASCII.GetBytes(encrypted ? "bcrypt" : "none"));
        PutString(whole, kdfOptions);
        PutUInt32(whole, 1);
        PutString(whole, publicBytes);
        PutString(whole, secretBytes);
        CryptographicOperations.ZeroMemory(seed);

        string body = Convert.ToBase64String(whole.ToArray());
        var text = new StringBuilder("-----BEGIN OPENSSH PRIVATE KEY-----\n");
        for (int at = 0; at < body.Length; at += 70)
        {
            text.Append(body, at, Math.Min(70, body.Length - at)).Append('\n');
        }

        text.Append("-----END OPENSSH PRIVATE KEY-----\n");
        return (text.ToString(), $"{KeyType} {Convert.ToBase64String(publicBytes)} {comment}");
    }

    /// <summary>The comment ssh-keygen gives a new key: the Windows user at this computer.</summary>
    public static string DefaultComment() => $"{Environment.UserName}@{Environment.MachineName}".ToLowerInvariant();

    /// <summary>Full control for the Windows user alone, nothing inherited.</summary>
    private static FileSecurity OwnerOnly()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    /// <summary>AES-256 in counter mode (the counter the whole IV, big-endian), as OpenSSH's aes256-ctr.</summary>
    private static byte[] AesCtr(byte[] key, byte[] iv, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        byte[] counter = (byte[])iv.Clone();
        byte[] output = new byte[data.Length];
        byte[] stream = new byte[16];
        for (int at = 0; at < data.Length; at += 16)
        {
            aes.EncryptEcb(counter, stream, PaddingMode.None);
            for (int index = 0; index < 16 && at + index < data.Length; index++)
            {
                output[at + index] = (byte)(data[at + index] ^ stream[index]);
            }

            for (int index = 15; index >= 0 && ++counter[index] == 0; index--)
            {
            }
        }

        return output;
    }

    private static void PutUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void PutString(Stream stream, ReadOnlySpan<byte> value)
    {
        PutUInt32(stream, (uint)value.Length);
        stream.Write(value);
    }
}
