using System.IO;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Ssh.App;

// The key files: where they are, how a path is shown, and opening them,
// the default ones too, with the passphrase asked for when one is encrypted.
public sealed partial class Session
{
    public static string ExpandPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        if (trimmed == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            trimmed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                trimmed[2..]);
        }

        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    /// <summary>The folder OpenSSH's default key lookup uses; SSH_KEY_DIR overrides it for tests.</summary>
    public static string KeyDirectory
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
            return string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
                : ExpandPath(overridePath);
        }
    }

    /// <summary>
    /// The files OpenSSH without -i tries, in its order, if they exist:
    /// id_rsa, id_ecdsa, id_ed25519.
    /// </summary>
    public static IReadOnlyList<string> DefaultKeyFiles()
    {
        string directory = KeyDirectory;
        return DefaultKeyNames
            .Select(name => Path.Combine(directory, name))
            .Where(File.Exists)
            .ToArray();
    }

    /// <summary>
    /// A key path as typed or saved: <c>~/.ssh/name</c> means the key folder,
    /// so it names the same file <see cref="DisplayKey"/> shows (SSH_KEY_DIR in tests).
    /// </summary>
    public static string ResolveKeyPath(string path)
    {
        string trimmed = path.Trim();
        return trimmed.StartsWith("~/.ssh/", StringComparison.Ordinal) || trimmed.StartsWith(@"~\.ssh\", StringComparison.Ordinal)
            ? Path.Combine(KeyDirectory, trimmed[7..])
            : ExpandPath(trimmed);
    }

    /// <summary>
    /// What kind of file a key path as typed or saved names: that of
    /// <paramref name="opened"/>, the file that would be opened, with
    /// <c>~</c> and <c>%…%</c> filled in (PLAN.md 2.3). Nothing is opened.
    /// The user's own profile is no share to ask about, also when Windows keeps
    /// it on one: it is open already.
    /// </summary>
    public static PathKind KindOfKey(string path, out string opened)
    {
        opened = ResolveKeyPath(path);
        PathKind kind = PathKinds.Of(opened);
        return kind == PathKind.Network && IsInOwnProfile(opened, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            ? PathKind.Local
            : kind;
    }

    /// <summary>By the text alone, so nothing is asked of a share; a way up again (<c>..</c>) counts as outside.</summary>
    internal static bool IsInOwnProfile(string opened, string profile) =>
        profile.Length > 0 &&
        opened.Replace('/', '\\').StartsWith(profile.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase) &&
        !opened.Split('/', '\\').Contains("..");

    /// <summary>Display name for a key: ~/.ssh/name for the key folder, else the path.</summary>
    public static string DisplayKey(string path)
    {
        // GetFullPath asks the disk for the long name of a part with "~" in it:
        // a share's path is compared as it is, since a key list shows it unasked.
        string full = KindOfKey(path, out string opened) is PathKind.Network or PathKind.Device ? opened : Path.GetFullPath(opened);
        string directory = Path.GetFullPath(KeyDirectory);
        if (string.Equals(Path.GetDirectoryName(full), directory, StringComparison.OrdinalIgnoreCase))
        {
            return $"~/.ssh/{Path.GetFileName(full)}";
        }

        return path;
    }

    /// <summary>
    /// A key file's public key blob without opening the key: the <c>.pub</c>
    /// beside it, else the clear header of an OpenSSH key file (an encrypted
    /// one too). Null when neither gives it.
    /// </summary>
    public static byte[]? PublicKeyOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            string pub = path + ".pub";
            if (File.Exists(pub) &&
                File.ReadAllText(pub).Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries) is [_, string base64, ..])
            {
                return Convert.FromBase64String(base64);
            }

            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024)
            {
                return null;
            }

            const string Begin = "-----BEGIN OPENSSH PRIVATE KEY-----";
            const string End = "-----END OPENSSH PRIVATE KEY-----";
            string text = File.ReadAllText(path);
            int begin = text.IndexOf(Begin, StringComparison.Ordinal);
            int end = text.IndexOf(End, StringComparison.Ordinal);
            if (begin < 0 || end < begin)
            {
                return null;
            }

            byte[] data = Convert.FromBase64String(string.Concat(text[(begin + Begin.Length)..end].Where(c => !char.IsWhiteSpace(c))));
            ReadOnlySpan<byte> magic = "openssh-key-v1\0"u8;
            if (!data.AsSpan().StartsWith(magic))
            {
                return null;
            }

            // cipher, kdf, kdf options, then the key count and the first public key.
            int position = magic.Length;
            for (int i = 0; i < 3; i++)
            {
                _ = ReadBlob(data, ref position);
            }

            return ReadUInt32(data, ref position) >= 1 ? ReadBlob(data, ref position) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static uint ReadUInt32(byte[] data, ref int position)
    {
        uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        position += 4;
        return value;
    }

    private static byte[] ReadBlob(byte[] data, ref int position)
    {
        uint length = ReadUInt32(data, ref position);
        if (length > data.Length - position)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "a length past the end of the key");
        }

        byte[] blob = data.AsSpan(position, (int)length).ToArray();
        position += (int)length;
        return blob;
    }

    private static (List<PrivateKeyFile> Keys, string? PassphraseUsed) LoadExplicitKey(AuthRequest auth)
    {
        string keyPath = ResolveKeyPath(auth.KeyPath);
        auth.KeyPaths = [DisplayKey(auth.KeyPath)];
        try
        {
            return ([OpenKey(keyPath, auth.Passphrase)], string.IsNullOrEmpty(auth.Passphrase) ? null : auth.Passphrase);
        }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new SshConnectException(
                $"key is encrypted — enter passphrase for {DisplayKey(auth.KeyPath)}", ex)
            {
                KeyPath = keyPath,
            };
        }
        catch (FileNotFoundException ex)
        {
            throw new SshConnectException($"key file not found: {keyPath}", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new SshConnectException($"key file not found: {keyPath}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SshConnectException($"cannot read key file: {keyPath}", ex);
        }
        catch (Exception ex) when (ex is SshException or CryptographicException)
        {
            string message = IsWrongPassphrase(ex)
                ? "wrong passphrase for the key"
                : OneLine(ex.Message);
            throw new SshConnectException(message, ex);
        }
    }

    private const string NoDefaultKey = "no default key in ~/.ssh (id_rsa, id_ecdsa, id_ed25519)";

    private static (List<PrivateKeyFile> Keys, string? PassphraseUsed) LoadDefaultKeys(AuthRequest auth)
    {
        IReadOnlyList<string> candidates = DefaultKeyFiles();
        if (candidates.Count == 0)
        {
            throw new SshConnectException(NoDefaultKey) { PasswordAllowed = true };
        }

        string? unreadable = null;
        var unencrypted = new List<(string Path, PrivateKeyFile File)>();
        var encrypted = new List<string>();
        foreach (string path in candidates)
        {
            try
            {
                unencrypted.Add((path, OpenKey(path, null)));
            }
            catch (SshPassPhraseNullOrEmptyException)
            {
                encrypted.Add(path);
            }
            catch (Exception ex) when (ex is SshConnectException or SshException or CryptographicException or IOException or UnauthorizedAccessException)
            {
                // Passed over, as ssh(1) does: named only when no key is left to offer.
                unreadable ??= ex is SshConnectException ? ex.Message : $"could not read default key {DisplayKey(path)}: {OneLine(ex.Message)}";
            }
        }

        if (unencrypted.Count > 0)
        {
            auth.KeyPaths = unencrypted.Select(item => DisplayKey(item.Path)).ToArray();
            return (unencrypted.Select(item => item.File).ToList(), null);
        }

        if (encrypted.Count == 0)
        {
            throw new SshConnectException(unreadable!) { PasswordAllowed = true };
        }

        string encryptedPath = encrypted[0];
        if (string.IsNullOrEmpty(auth.Passphrase))
        {
            throw new SshConnectException(
                $"key is encrypted — enter passphrase for {DisplayKey(encryptedPath)}")
            {
                KeyPath = encryptedPath,
            };
        }

        try
        {
            var file = OpenKey(encryptedPath, auth.Passphrase);
            auth.KeyPaths = [DisplayKey(encryptedPath)];
            return ([file], auth.Passphrase);
        }
        catch (Exception ex) when (ex is SshException or CryptographicException)
        {
            string message = IsWrongPassphrase(ex)
                ? $"wrong passphrase for the key {DisplayKey(encryptedPath)}"
                : OneLine(ex.Message);
            throw new SshConnectException(message, ex);
        }
    }

    /// <summary>
    /// Asks for the passphrase at most three times, as ssh(1) does; a null
    /// answer cancels the login, and three wrong ones fail as before.
    /// </summary>
    private static (List<PrivateKeyFile> Keys, string? PassphraseUsed) AskForEncryptedKey(
        string keyPath,
        AuthRequest auth,
        bool isDefault)
    {
        string name = KeyDisplayName(keyPath);
        for (int attempt = 0; ; attempt++)
        {
            // Null once the session was disposed meanwhile (ForgetQuestions): a cancel.
            string? passphrase = auth.AskPassphrase?.Invoke(name, attempt);
            if (passphrase is null)
            {
                throw new SshConnectException("login cancelled") { Cancelled = true };
            }

            try
            {
                var file = OpenKey(keyPath, passphrase);
                auth.KeyPaths = [DisplayKey(keyPath)];
                return ([file], passphrase);
            }
            catch (Exception ex) when (ex is SshPassPhraseNullOrEmptyException || IsWrongPassphrase(ex))
            {
                // Enter alone is a wrong passphrase too: it asks again, and the
                // third ends the tab. It used to escape the connect (a frozen
                // tab, and a crash from Duplicate, 2026-12-11).
                if (attempt == 2)
                {
                    string message = isDefault
                        ? $"wrong passphrase for the key {DisplayKey(keyPath)}"
                        : "wrong passphrase for the key";
                    throw new SshConnectException(message, ex);
                }
            }
            catch (Exception ex) when (ex is SshException or UnauthorizedAccessException)
            {
                throw new SshConnectException($"cannot read the key {DisplayKey(keyPath)}: {OneLine(ex.Message)}", ex);
            }
        }
    }

    internal static bool IsWrongPassphrase(Exception ex) =>
        ex is CryptographicException ||
        (ex is SshException && ex.Message.Contains("random check bytes", StringComparison.OrdinalIgnoreCase));

    /// <summary>The key's .pub comment, else its file name.</summary>
    private static string KeyDisplayName(string path)
    {
        string resolved = ResolveKeyPath(path);
        try
        {
            string publicKey = resolved + ".pub";
            if (File.Exists(publicKey))
            {
                string[] parts = File.ReadAllText(publicKey).Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                // It is printed in the terminal, and the file may be somebody else's: one line, no escapes.
                if (parts.Length == 3 && KeyboardInteractivePolicy.PromptText(parts[2].Trim().Split('\n')[0]) is { Length: > 0 } comment)
                {
                    return comment;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file name is the fallback.
        }

        return Path.GetFileName(resolved);
    }

    /// <summary>
    /// A key and, as OpenSSH finds it, the certificate <c>&lt;key&gt;-cert.pub</c>
    /// beside it (PLAN.md 2.3). A certificate for another key is an error.
    /// </summary>
    private static PrivateKeyFile OpenKey(string path, string? passphrase)
    {
        string certificate = path + "-cert.pub";
        if (!File.Exists(certificate))
        {
            return ReadKey(path, passphrase);
        }

        try
        {
            return ReadKey(path, passphrase, certificate);
        }
        catch (ArgumentException ex)
        {
            throw new SshConnectException($"{DisplayKey(certificate)} does not certify {DisplayKey(path)}", ex);
        }
    }

    /// <summary>
    /// A key file, with what SSH.NET throws made into the three cases every
    /// caller handles: an encrypted PKCS#8 key without a passphrase is
    /// <see cref="SshPassPhraseNullOrEmptyException"/>, with a wrong one a
    /// <see cref="CryptographicException"/>, and a file it cannot read
    /// (DSA, damaged base64, …) an <see cref="SshConnectException"/>; an
    /// <see cref="ArgumentException"/> from a cut-short key is damaged too
    /// unless a certificate was passed, where OpenKey names the certificate
    /// mismatch. Nothing else reaches an async void caller and ends the app.
    /// </summary>
    internal static PrivateKeyFile ReadKey(string path, string? passphrase, string? certificate = null)
    {
        try
        {
            return certificate is null ? new PrivateKeyFile(path, passphrase) : new PrivateKeyFile(path, passphrase, certificate);
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException ex)
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                throw new SshPassPhraseNullOrEmptyException("the key is encrypted");
            }

            throw new CryptographicException("wrong passphrase", ex);
        }
        catch (SshException ex) when (!string.IsNullOrEmpty(passphrase) &&
            (ex is SshConnectionException { DisconnectReason: DisconnectReason.MacError } ||
             ex.Message.StartsWith("MAC verification failed", StringComparison.Ordinal) ||
             ex.Message.StartsWith("Invalid passphrase", StringComparison.Ordinal)))
        {
            // AES-GCM and ChaCha20-Poly1305 (MAC error), PuTTY (MAC
            // verification failed) and ssh.com (Invalid passphrase) keys all
            // mean a wrong passphrase here, as PKCS#8 above does.
            throw new CryptographicException("wrong passphrase", ex);
        }
        catch (Exception ex) when ((ex is not (SshException or CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)) ||
            (ex is ArgumentException && certificate is null))
        {
            string reason = ex is ArgumentException ? "the file is damaged" : OneLine(ex.Message);
            throw new SshConnectException($"cannot read the key {DisplayKey(path)}: {reason}", ex);
        }
    }

    private static void DisposeKeys(List<PrivateKeyFile>? keyFiles)
    {
        if (keyFiles is null)
        {
            return;
        }

        foreach (PrivateKeyFile file in keyFiles)
        {
            try
            {
                file.Dispose();
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException)
            {
                // Shutdown best effort.
            }
        }
    }
}
