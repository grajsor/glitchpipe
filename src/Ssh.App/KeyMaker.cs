using System.Buffers.Binary;
using System.Buffers.Text;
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

        // As a key file it would stop ssh.exe for every host.
        if (trimmed.ToUpperInvariant() is "CONFIG" or "KNOWN_HOSTS" or "AUTHORIZED_KEYS")
        {
            return $"{trimmed} is a file of ssh's own";
        }

        // Windows drops the dot from the key's name and keeps it in the .pub's.
        if (trimmed.EndsWith('.'))
        {
            return "the name ends in a dot";
        }

        return trimmed.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? "the name ends in .pub" : null;
    }

    /// <summary>
    /// Writes a new key and its <c>.pub</c> to <paramref name="path"/>: the key
    /// file readable by the Windows user alone, neither file written over
    /// (<see cref="IOException"/> when one exists). Returns the public line.
    /// </summary>
    public static string Write(string path, string? passphrase, string comment) =>
        Write(path, passphrase, comment, static (stream, bytes) => stream.Write(bytes));

    /// <summary><see cref="Write(string, string?, string)"/> with the key file's write given: a test makes it fail.</summary>
    internal static string Write(string path, string? passphrase, string comment, Action<FileStream, byte[]> writePrivate)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentNullException.ThrowIfNull(writePrivate);
        if (File.Exists(path) || File.Exists(path + ".pub"))
        {
            throw new IOException($"{Path.GetFileName(path)} exists");
        }

        (byte[] privateFile, string publicLine) = Make(passphrase, comment);
        bool keyMade = false;
        bool pubMade = false;
        try
        {
            using (FileStream stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 1, FileOptions.None, OwnerOnly()))
            {
                keyMade = true;
                writePrivate(stream, privateFile);
            }

            using var pub = new FileStream(path + ".pub", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            pubMade = true;
            using var writer = new StreamWriter(pub, new UTF8Encoding(false));
            writer.Write(publicLine + "\n");
        }
        catch
        {
            // Neither a partial key nor a key without its .pub is left behind;
            // CreateNew made both files ours.
            if (pubMade)
            {
                File.Delete(path + ".pub");
            }

            if (keyMade)
            {
                File.Delete(path);
            }

            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateFile);
        }

        return publicLine;
    }

    /// <summary>
    /// <see cref="Write"/> off the caller's thread, its folder created; back on the
    /// caller's context, a key nobody wants any more (<paramref name="stillWanted"/>
    /// false: the box was cancelled meanwhile) is deleted with its <c>.pub</c> and
    /// false returned (D24).
    /// </summary>
    public static async Task<bool> WriteAsync(string path, string? passphrase, string comment, Func<bool> stillWanted)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(stillWanted);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            Write(path, passphrase, comment);
        }).ConfigureAwait(true);
        if (stillWanted())
        {
            return true;
        }

        try
        {
            try
            {
                File.Delete(path);
            }
            finally
            {
                File.Delete(path + ".pub");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{Path.GetFileName(path)} was made after Cancel and could not be deleted: {ex.Message}", ex);
        }

        return false;
    }

    /// <summary>
    /// The key file's ASCII bytes (the caller zeroes them) and its public line
    /// (<c>ssh-ed25519 AAAA… comment</c>). Every plaintext buffer is zeroed (D9).
    /// </summary>
    public static (byte[] PrivateFile, string PublicLine) Make(string? passphrase, string comment)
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
        byte[] commentBytes = Encoding.UTF8.GetBytes(comment);
        byte[] pair = [.. seed, .. publicKey];
        byte[]? passphraseBytes = null;
        byte[]? keyAndIv = null;
        byte[]? key = null;
        byte[]? iv = null;
        byte[]? plain = null;
        MemoryStream? whole = null;

        // Sized up front so neither stream reallocates and leaves a copy behind.
        var secret = new MemoryStream(8 + (4 + 11) + (4 + 32) + (4 + 64) + (4 + commentBytes.Length) + blockSize);
        try
        {
            uint check = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
            PutUInt32(secret, check);
            PutUInt32(secret, check);
            PutString(secret, Encoding.ASCII.GetBytes(KeyType));
            PutString(secret, publicKey);
            PutString(secret, pair);
            PutString(secret, commentBytes);
            for (byte pad = 1; secret.Length % blockSize != 0; pad++)
            {
                secret.WriteByte(pad);
            }

            plain = secret.ToArray();
            byte[] secretBytes = plain;
            byte[] kdfOptions = [];
            if (encrypted)
            {
                byte[] salt = RandomNumberGenerator.GetBytes(16);
                var options = new MemoryStream();
                PutString(options, salt);
                PutUInt32(options, Rounds);
                kdfOptions = options.ToArray();

                keyAndIv = new byte[48];
                passphraseBytes = Encoding.UTF8.GetBytes(passphrase!);
                new BCrypt().Pbkdf(passphraseBytes, salt, Rounds, keyAndIv);
                key = keyAndIv[..32];
                iv = keyAndIv[32..];
                secretBytes = AesCtr(key, iv, plain);
            }

            whole = new MemoryStream(15 + (4 + 10) + (4 + 6) + (4 + kdfOptions.Length) + 4 + (4 + publicBytes.Length) + (4 + secretBytes.Length));
            whole.Write("openssh-key-v1\0"u8);
            PutString(whole, Encoding.ASCII.GetBytes(encrypted ? "aes256-ctr" : "none"));
            PutString(whole, Encoding.ASCII.GetBytes(encrypted ? "bcrypt" : "none"));
            PutString(whole, kdfOptions);
            PutUInt32(whole, 1);
            PutString(whole, publicBytes);
            PutString(whole, secretBytes);
            return (Armor(whole.GetBuffer().AsSpan(0, (int)whole.Length)), $"{KeyType} {Convert.ToBase64String(publicBytes)} {comment}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(pair);
            CryptographicOperations.ZeroMemory(passphraseBytes);
            CryptographicOperations.ZeroMemory(keyAndIv);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(iv);
            CryptographicOperations.ZeroMemory(secret.GetBuffer());
            CryptographicOperations.ZeroMemory(plain);
            if (whole is not null)
            {
                CryptographicOperations.ZeroMemory(whole.GetBuffer());
            }
        }
    }

    /// <summary>
    /// The OpenSSH armor of <paramref name="blob"/> as ASCII bytes: the header,
    /// base64 in lines of 70, the footer; built without a <see cref="string"/>.
    /// </summary>
    internal static byte[] Armor(ReadOnlySpan<byte> blob)
    {
        ReadOnlySpan<byte> header = "-----BEGIN OPENSSH PRIVATE KEY-----\n"u8;
        ReadOnlySpan<byte> footer = "-----END OPENSSH PRIVATE KEY-----\n"u8;
        const int Line = 70;
        byte[] base64 = new byte[Base64.GetMaxEncodedToUtf8Length(blob.Length)];
        try
        {
            Base64.EncodeToUtf8(blob, base64, out _, out int written);
            byte[] result = new byte[header.Length + written + ((written + Line - 1) / Line) + footer.Length];
            header.CopyTo(result);
            int at = header.Length;
            for (int from = 0; from < written; from += Line)
            {
                int length = Math.Min(Line, written - from);
                base64.AsSpan(from, length).CopyTo(result.AsSpan(at));
                at += length;
                result[at++] = (byte)'\n';
            }

            footer.CopyTo(result.AsSpan(at));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(base64);
        }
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

        CryptographicOperations.ZeroMemory(counter);
        CryptographicOperations.ZeroMemory(stream);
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
