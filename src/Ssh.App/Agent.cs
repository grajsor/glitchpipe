using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace Ssh.App;

/// <summary>
/// Keys held by an SSH agent (PLAN.md 2.3): the Windows OpenSSH agent's pipe
/// <c>\\.\pipe\openssh-ssh-agent</c>, or the pipe <c>SSH_AUTH_SOCK</c> names
/// (Pageant's, from <c>pageant --openssh-config</c>). The agent signs; no key
/// ever leaves it.
/// </summary>
public static class SshAgent
{
    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte SignRequest = 13;
    private const byte SignResponse = 14;
    private const uint RsaSha2_256 = 2;
    private const uint RsaSha2_512 = 4;
    private const int TimeoutMilliseconds = 3000;

    public static string PipePath =>
        Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") is { } path && path.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
            ? path
            : @"\\.\pipe\openssh-ssh-agent";

    /// <summary>The agent's keys as SSH.NET signs with them, allow-listed. Blocks on the pipe: not on the UI thread.</summary>
    public static IPrivateKeySource Keys()
    {
        byte[] answer;
        try
        {
            answer = Exchange([RequestIdentities]);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            throw new SshConnectException($"no SSH agent at {PipePath} · start the OpenSSH Authentication Agent, or set SSH_AUTH_SOCK", ex);
        }

        if (answer.Length < 5 || answer[0] != IdentitiesAnswer)
        {
            throw new SshConnectException($"the SSH agent at {PipePath} did not list its keys");
        }

        var reader = new Reader(answer, 1);
        uint count = reader.UInt32();
        var algorithms = new List<HostAlgorithm>();
        for (uint i = 0; i < count; i++)
        {
            byte[] blob = reader.Bytes();
            _ = reader.Bytes(); // comment
            string type = Encoding.ASCII.GetString(new Reader(blob, 0).Bytes());
            algorithms.AddRange(type switch
            {
                "ssh-rsa" => [new AgentKey("rsa-sha2-512", blob, RsaSha2_512), new AgentKey("rsa-sha2-256", blob, RsaSha2_256)],
                "ssh-rsa-cert-v01@openssh.com" => [new AgentKey("rsa-sha2-512-cert-v01@openssh.com", blob, RsaSha2_512),
                    new AgentKey("rsa-sha2-256-cert-v01@openssh.com", blob, RsaSha2_256)],
                _ => [new AgentKey(type, blob, 0)],
            });
        }

        // Certificates first, as for key files; nothing the allow-list lacks.
        HostAlgorithm[] allowed = [.. algorithms
            .Where(algorithm => AllowList.UserKey.Contains(algorithm.Name, StringComparer.Ordinal))
            .OrderBy(algorithm => algorithm.Name.EndsWith("-cert-v01@openssh.com", StringComparison.Ordinal) ? 0 : 1)];
        if (allowed.Length == 0)
        {
            throw new SshConnectException(count == 0
                ? "the SSH agent has no keys · add one with ssh-add"
                : "the SSH agent has no key the allow-list accepts (ed25519, ecdsa, rsa)");
        }

        return new AgentKeys(allowed);
    }

    private static byte[] Sign(byte[] blob, byte[] data, uint flags)
    {
        var request = new MemoryStream();
        request.WriteByte(SignRequest);
        WriteBytes(request, blob);
        WriteBytes(request, data);
        WriteUInt32(request, flags);
        byte[] answer = Exchange(request.ToArray());
        if (answer.Length < 5 || answer[0] != SignResponse)
        {
            // Locked, a confirmation refused, or the key is gone.
            throw new SshConnectException("the SSH agent did not sign · is it locked, or was the key removed?");
        }

        return new Reader(answer, 1).Bytes();
    }

    /// <summary>One request, one answer, on a fresh connection.</summary>
    private static byte[] Exchange(byte[] message)
    {
        string name = PipePath[@"\\.\pipe\".Length..];
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        pipe.Connect(TimeoutMilliseconds);
        byte[] length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)message.Length);
        pipe.Write(length);
        pipe.Write(message);
        pipe.Flush();
        pipe.ReadExactly(length);
        uint size = BinaryPrimitives.ReadUInt32BigEndian(length);
        if (size > 256 * 1024)
        {
            throw new IOException("the SSH agent's answer is too large");
        }

        byte[] answer = new byte[size];
        pipe.ReadExactly(answer);
        return answer;
    }

    private static void WriteBytes(Stream stream, byte[] value)
    {
        WriteUInt32(stream, (uint)value.Length);
        stream.Write(value);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private sealed class Reader(byte[] data, int position)
    {
        private int _position = position;

        public uint UInt32()
        {
            if (_position + 4 > data.Length)
            {
                throw new SshConnectException("the SSH agent's answer is malformed");
            }

            uint value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_position, 4));
            _position += 4;
            return value;
        }

        public byte[] Bytes()
        {
            int length = checked((int)UInt32());
            if (length < 0 || _position + length > data.Length)
            {
                throw new SshConnectException("the SSH agent's answer is malformed");
            }

            byte[] value = data.AsSpan(_position, length).ToArray();
            _position += length;
            return value;
        }
    }

    private sealed class AgentKeys(IReadOnlyCollection<HostAlgorithm> algorithms) : IPrivateKeySource
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = algorithms;
    }

    /// <summary>One signature algorithm of one agent key; <see cref="Sign"/> asks the agent.</summary>
    private sealed class AgentKey(string name, byte[] blob, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => blob;

        public override byte[] Sign(byte[] data) => SshAgent.Sign(blob, data, flags);

        public override bool VerifySignature(byte[] data, byte[] signature) => false; // never asked of a user key
    }
}
