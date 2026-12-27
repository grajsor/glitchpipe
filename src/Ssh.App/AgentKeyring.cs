using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Ssh.App;

/// <summary>One key an SSH agent holds: its public key blob and comment (PLAN.md 3.10, the agent's keys).</summary>
public sealed record AgentIdentity(byte[] Blob, string Comment)
{
    /// <summary><c>ed25519</c>, <c>rsa 3072</c>, <c>ecdsa 384</c>, else the blob's own name.</summary>
    public string Type => AgentKeyring.TypeOf(Blob);

    /// <summary><c>SHA256:</c> and the blob's SHA-256 in base64 without padding, as ssh-keygen -l prints it.</summary>
    public string Fingerprint => "SHA256:" + Convert.ToBase64String(SHA256.HashData(Blob)).TrimEnd('=');

    /// <summary>The fingerprint shortened for a row: its first four and last three characters.</summary>
    public string ShortFingerprint
    {
        get
        {
            string body = Fingerprint["SHA256:".Length..];
            return body.Length > 10 ? $"SHA256:{body[..4]}…{body[^3..]}" : Fingerprint;
        }
    }
}

/// <summary>
/// The agent's keys (PLAN.md 3.10): list, add from a key file, remove. Each call
/// is one request on a fresh connection to the agent's pipe; all block, so
/// call them off the UI thread.
/// </summary>
public static class AgentKeyring
{
    private const byte Failure = 5;
    private const byte Success = 6;
    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte AddIdentity = 17;
    private const byte RemoveIdentity = 18;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>What the card says when there is no agent to talk to.</summary>
    public static string NoAgentText =>
        $"no SSH agent at {SshAgent.PipePath} · start the OpenSSH Authentication Agent service (Windows' Services, as an administrator)";

    /// <summary>The agent's keys in its order; <see cref="SshConnectException"/> with <see cref="NoAgentText"/> when there is none, or with what is wrong with its name.</summary>
    public static IReadOnlyList<AgentIdentity> List()
    {
        try
        {
            _ = SshAgent.PipeName();
        }
        catch (SshAgent.BadPipeNameException ex)
        {
            // Said here: a pipe of that name does not exist either.
            throw new SshConnectException(ex.Message, ex);
        }

        if (!SshAgent.PipeExists())
        {
            // At once: a missing pipe would cost the connect timeout.
            throw new SshConnectException(NoAgentText);
        }

        byte[] answer = Exchange([RequestIdentities]);
        if (answer.Length < 5 || answer[0] != IdentitiesAnswer)
        {
            throw new SshConnectException("the SSH agent's answer is malformed");
        }

        int position = 1;
        uint count = ReadUInt32(answer, ref position);
        var keys = new List<AgentIdentity>();
        for (uint i = 0; i < count; i++)
        {
            byte[] blob = ReadBytes(answer, ref position);
            string comment = Encoding.UTF8.GetString(ReadBytes(answer, ref position));
            keys.Add(new AgentIdentity(blob, comment));
        }

        return keys;
    }

    /// <summary>
    /// Adds the key in <paramref name="keyPath"/>, with its <c>.pub</c>'s comment
    /// (else the file name). An encrypted key without <paramref name="passphrase"/>
    /// throws <see cref="SshPassPhraseNullOrEmptyException"/>; a wrong one, SSH.NET's
    /// own exception; a refusal, <see cref="SshConnectException"/>.
    /// </summary>
    public static void Add(string keyPath, string? passphrase)
    {
        ArgumentNullException.ThrowIfNull(keyPath);
        using var file = Session.ReadKey(keyPath, string.IsNullOrEmpty(passphrase) ? null : passphrase);
        byte[] answer = Exchange(AddMessage(file.Key, CommentFor(keyPath)));
        if (answer.Length != 1 || answer[0] != Success)
        {
            throw new SshConnectException(answer.Length == 1 && answer[0] == Failure ? "the agent refused the key" : "the SSH agent's answer is malformed");
        }
    }

    /// <summary>Removes the key with this public blob from the agent.</summary>
    public static void Remove(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        var message = new MemoryStream();
        message.WriteByte(RemoveIdentity);
        PutString(message, blob);
        byte[] answer = Exchange(message.ToArray());
        if (answer.Length != 1 || answer[0] != Success)
        {
            throw new SshConnectException(answer.Length == 1 && answer[0] == Failure ? "the agent refused to remove the key" : "the SSH agent's answer is malformed");
        }
    }

    /// <summary>
    /// <c>SSH_AGENTC_ADD_IDENTITY</c> for <paramref name="key"/>, as OpenSSH's
    /// ssh-add sends it: ed25519 its public key and seed with the public key;
    /// RSA n, e, d, iqmp, p, q; ECDSA its curve, point and private value.
    /// </summary>
    public static byte[] AddMessage(Key key, string comment)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(comment);
        var message = new MemoryStream();
        message.WriteByte(AddIdentity);
        switch (key)
        {
            case ED25519Key ed:
                PutString(message, "ssh-ed25519"u8);
                PutString(message, ed.PublicKey);
                PutString(message, [.. ed.PrivateKey.AsSpan(0, 32), .. ed.PublicKey]);
                break;
            case RsaKey rsa:
                PutString(message, "ssh-rsa"u8);
                PutMpint(message, rsa.Modulus);
                PutMpint(message, rsa.Exponent);
                PutMpint(message, rsa.D);
                PutMpint(message, rsa.InverseQ);
                PutMpint(message, rsa.P);
                PutMpint(message, rsa.Q);
                break;
            case EcdsaKey ecdsa:
            {
                // The type, curve and point as the public blob has them.
                byte[] blob = new KeyHostAlgorithm(ecdsa.ToString(), ecdsa).Data;
                int position = 0;
                byte[] type = ReadBytes(blob, ref position);
                byte[] curve = ReadBytes(blob, ref position);
                byte[] point = ReadBytes(blob, ref position);
                PutString(message, type);
                PutString(message, curve);
                PutString(message, point);
                PutMpint(message, new BigInteger(ecdsa.PrivateKey ?? throw new SshConnectException("the ECDSA key has no private part"), isUnsigned: true, isBigEndian: true));
                break;
            }

            default:
                throw new SshConnectException($"a {key} key cannot be added to the agent");
        }

        PutString(message, Encoding.UTF8.GetBytes(comment));
        return message.ToArray();
    }

    /// <summary>The comment a key goes to the agent with: its <c>.pub</c>'s, else the file's name.</summary>
    public static string CommentFor(string keyPath)
    {
        ArgumentNullException.ThrowIfNull(keyPath);
        try
        {
            string[] parts = File.ReadAllText(keyPath + ".pub").Split('\n')[0].Trim().Split(' ', 3);
            if (parts.Length == 3 && parts[2].Trim().Length > 0)
            {
                return parts[2].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No .pub: the file's name.
        }

        return Path.GetFileName(keyPath);
    }

    /// <summary>The key's type for a row.</summary>
    public static string TypeOf(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        try
        {
            int position = 0;
            string name = Encoding.ASCII.GetString(ReadBytes(blob, ref position));
            switch (name)
            {
                case "ssh-ed25519":
                    return "ed25519";
                case "ssh-rsa":
                    return $"rsa {(RsaBits(blob) + 7) / 8 * 8}";
                default:
                    return name.StartsWith("ecdsa-sha2-nistp", StringComparison.Ordinal) ? "ecdsa " + name["ecdsa-sha2-nistp".Length..] : name;
            }
        }
        catch (SshConnectException)
        {
            return "unknown";
        }
    }

    /// <summary>The length of an RSA public key; an <see cref="SshConnectException"/> when it cannot be read.</summary>
    internal static int RsaBits(byte[] blob)
    {
        int position = 0;
        _ = ReadBytes(blob, ref position); // the type
        _ = ReadBytes(blob, ref position); // e
        return (int)new BigInteger(ReadBytes(blob, ref position), isUnsigned: true, isBigEndian: true).GetBitLength();
    }

    /// <summary>One request on a fresh connection; no pipe is <see cref="NoAgentText"/>, somebody else's says whose.</summary>
    private static byte[] Exchange(byte[] message)
    {
        try
        {
            return SshAgent.ExchangeAsync(message, Timeout).GetAwaiter().GetResult();
        }
        catch (SshAgent.BadPipeNameException ex)
        {
            // The name itself is wrong: say that, not "no agent".
            throw new SshConnectException(ex.Message, ex);
        }
        catch (SshAgent.UntrustedPipeException ex)
        {
            // Not "no agent": the message says whose pipe it is.
            throw new SshConnectException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is TimeoutException or FileNotFoundException or UnauthorizedAccessException ||
                                   (ex is IOException && ex is not EndOfStreamException))
        {
            throw new SshConnectException(NoAgentText, ex);
        }
    }

    private static uint ReadUInt32(byte[] data, ref int position)
    {
        if (position + 4 > data.Length)
        {
            throw new SshConnectException("the SSH agent's answer is malformed");
        }

        uint value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        position += 4;
        return value;
    }

    internal static byte[] ReadBytes(byte[] data, ref int position)
    {
        uint length = ReadUInt32(data, ref position);
        if (length > (uint)(data.Length - position))
        {
            throw new SshConnectException("the SSH agent's answer is malformed");
        }

        byte[] value = data.AsSpan(position, (int)length).ToArray();
        position += (int)length;
        return value;
    }

    private static void PutString(Stream stream, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        stream.Write(length);
        stream.Write(value);
    }

    /// <summary>An SSH mpint: big-endian two's complement, a zero byte first when the top bit is set, zero empty.</summary>
    private static void PutMpint(Stream stream, BigInteger value) =>
        PutString(stream, value.IsZero ? [] : value.ToByteArray(isUnsigned: false, isBigEndian: true));
}
