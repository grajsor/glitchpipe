using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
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

    private const string PipePrefix = @"\\.\pipe\";

    /// <summary>
    /// <c>SSH_AUTH_SOCK</c> when it is a local pipe, else the Windows OpenSSH agent's.
    /// Anything after <c>\\.\pipe\</c> must be a plain pipe name: no further path.
    /// </summary>
    public static string PipePath =>
        Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") is { } path && path.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase)
            ? path
            : PipePrefix + "openssh-ssh-agent";

    /// <summary>A malformed SSH_AUTH_SOCK; it stays an IOException for the forwarding Bind (D-10).</summary>
    internal sealed class BadPipeNameException(string message) : IOException(message)
    {
    }

    /// <summary>The pipe's owner is not trusted; an IOException for the forwarding Bind, as above.</summary>
    internal sealed class UntrustedPipeException(string message) : IOException(message)
    {
    }

    internal static string PipeName()
    {
        string name = PipePath[PipePrefix.Length..];
        if (name.Length is 0 or > 256 || name.IndexOfAny(['\\', '/']) >= 0 || name.Contains("..", StringComparison.Ordinal) ||
            name.Any(char.IsControl))
        {
            // An I/O failure like a dead pipe: the forwarding channel's Bind
            // catches it and answers the server (vetting D-10); a
            // SshConnectException there faulted the task unanswered.
            throw new BadPipeNameException($"SSH_AUTH_SOCK {PipePath} is not a pipe name (\\\\.\\pipe\\name)");
        }

        return name;
    }

    /// <summary>The agent's keys as SSH.NET signs with them, allow-listed. Blocks on the pipe: not on the UI thread.</summary>
    /// <param name="timeout">How long the agent may take to answer; the app's default is 5 s.</param>
    public static IPrivateKeySource Keys(TimeSpan? timeout = null)
    {
        try
        {
            _ = PipeName();
        }
        catch (BadPipeNameException ex)
        {
            // The name itself is wrong: say that, not "start the agent".
            throw new SshConnectException(ex.Message, ex);
        }

        byte[] answer;
        try
        {
            answer = ExchangeAsync([RequestIdentities], timeout ?? TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (UntrustedPipeException ex)
        {
            // There is a pipe, but not one to use: say whose it is.
            throw new SshConnectException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            throw new SshConnectException($"no SSH agent at {PipePath} · start the OpenSSH Authentication Agent, or set SSH_AUTH_SOCK", ex);
        }

        try
        {
            return ParseIdentities(answer);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or DecoderFallbackException)
        {
            throw new SshConnectException($"the SSH agent at {PipePath} sent a malformed answer", ex);
        }
    }

    /// <summary>
    /// The agent's keys among <paramref name="publicKeys"/> (public key blobs),
    /// as ssh(1) signs with the agent's unlocked copy of an encrypted key file.
    /// Null when there is no agent or it holds none of them: the caller asks
    /// for the passphrase as before. Blocks on the pipe: not on the UI thread.
    /// </summary>
    public static IPrivateKeySource? KeysFor(IReadOnlyCollection<byte[]> publicKeys)
    {
        ArgumentNullException.ThrowIfNull(publicKeys);
        if (publicKeys.Count == 0 || !PipeExists())
        {
            return null;
        }

        IPrivateKeySource all;
        try
        {
            all = Keys();
        }
        catch (SshConnectException)
        {
            return null;
        }

        HostAlgorithm[] matching = [.. all.HostKeyAlgorithms
            .Where(algorithm => publicKeys.Any(key => algorithm.Data.AsSpan().SequenceEqual(key)))];
        return matching.Length == 0 ? null : new AgentKeys(matching);
    }

    /// <summary>
    /// The agent's comment for a public-key blob, when it lists the key; null
    /// otherwise (no agent, no such key, or a malformed answer). Best effort:
    /// the sign question falls back to the key's fingerprint.
    /// </summary>
    public static string? CommentFor(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        try
        {
            byte[] answer = ExchangeAsync([RequestIdentities], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (answer.Length < 5 || answer[0] != IdentitiesAnswer)
            {
                return null;
            }

            var reader = new Reader(answer, 1);
            uint count = reader.UInt32();
            for (uint i = 0; i < count; i++)
            {
                byte[] listed = reader.Bytes();
                byte[] comment = reader.Bytes();
                if (listed.AsSpan().SequenceEqual(blob))
                {
                    return Encoding.UTF8.GetString(comment);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or SshConnectException or ArgumentException or OverflowException)
        {
            return null;
        }

        return null;
    }

    /// <summary>Whether the agent's pipe is there, without the connect timeout a missing one costs.</summary>
    internal static bool PipeExists()
    {
        try
        {
            string name = PipeName();
            return Directory.EnumerateFiles(PipePrefix).Any(path =>
                string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshConnectException or ArgumentException)
        {
            return false;
        }
    }

    private static AgentKeys ParseIdentities(byte[] answer)
    {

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

        // Certificates first, as for key files; nothing the allow-list lacks. A server refuses a key, not its hash,
        // and counts every offer: an RSA key's second one waits until each key was offered once.
        HostAlgorithm[] allowed = [.. algorithms
            .Where(algorithm => AllowList.UserKey.Contains(algorithm.Name, StringComparer.Ordinal))
            .OrderBy(algorithm => algorithm.Name.StartsWith("rsa-sha2-256", StringComparison.Ordinal) ? 2
                : algorithm.Name.EndsWith("-cert-v01@openssh.com", StringComparison.Ordinal) ? 0 : 1)];
        if (allowed.Length == 0)
        {
            throw new SshConnectException(count == 0
                ? "the SSH agent has no keys · add one with ssh-add"
                : "the SSH agent has no key the allow-list accepts (ed25519, ecdsa, rsa)");
        }

        return new AgentKeys(allowed);
    }

    /// <summary>Asks the agent to sign; <paramref name="expected"/> is the signature format name it must use.</summary>
    private static byte[] Sign(byte[] blob, byte[] data, uint flags, string expected)
    {
        var request = new MemoryStream();
        request.WriteByte(SignRequest);
        WriteBytes(request, blob);
        WriteBytes(request, data);
        WriteUInt32(request, flags);
        byte[] answer = ExchangeAsync(request.ToArray(), TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        if (answer.Length < 5 || answer[0] != SignResponse)
        {
            // Locked, a confirmation refused, or the key is gone.
            throw new SshConnectException("the SSH agent did not sign · is it locked, or was the key removed?");
        }

        byte[] signature = new Reader(answer, 1).Bytes();

        // An agent answers for itself: never pass on a signature of another
        // kind than asked (an ssh-rsa SHA-1 one for an rsa-sha2-512 request).
        string kind = Encoding.ASCII.GetString(new Reader(signature, 0).Bytes());
        if (kind != expected || !AllowList.UserKey.Contains(kind, StringComparer.Ordinal))
        {
            throw new SshConnectException($"the SSH agent signed with {kind}, not {expected}");
        }

        return signature;
    }

    /// <summary>
    /// A connection to the agent for a forwarded agent channel: the server talks
    /// to the agent itself through it.
    /// </summary>
    public static Stream OpenPipe() => ConnectTrusted();

    /// <summary>
    /// The one way to the agent's pipe: connected, and its owner checked on the
    /// handle that is then used, before a byte is sent. Any account can make a
    /// pipe of this name while no agent runs, and would be given requests and
    /// even private keys (AgentKeyring.Add).
    /// </summary>
    private static NamedPipeClientStream ConnectTrusted()
    {
        // Overlapped: one thread reads the agent's answers while another writes
        // the server's requests. On a synchronous handle Windows serialises the
        // two, and the write waits behind the read forever.
        // Identification: the agent sees who asks but cannot act as the user.
        // The Windows agent and Pageant need no more: OpenSSH's own ssh-add
        // connects the same way, and neither impersonates the pipe's client.
        var pipe = new NamedPipeClientStream(".", PipeName(), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(TimeoutMilliseconds);
            SecurityIdentifier? owner = OwnerOf(pipe);
            if (!IsTrustedOwner(owner))
            {
                throw new UntrustedPipeException($"the SSH agent's pipe belongs to {AccountName(owner)} · it is not used");
            }

            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>The owner of the pipe behind the open handle; null when it cannot be read.</summary>
    private static SecurityIdentifier? OwnerOf(NamedPipeClientStream pipe)
    {
        try
        {
            return pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (Exception ex) when (ex is SystemException and not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a pipe of <paramref name="owner"/> may be the agent's: this user's,
    /// the owner of what this process makes (an elevated one's objects belong to
    /// the administrators), SYSTEM's or the administrators'. Unknown is not trusted.
    /// </summary>
    internal static bool IsTrustedOwner(SecurityIdentifier? owner)
    {
        if (owner is null)
        {
            return false;
        }

        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        return owner == me.User || owner == me.Owner ||
            owner.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }

    /// <summary>
    /// The account's name for the message, else its SID: a name nobody knows, or
    /// one only an unreachable domain could tell, is not waited for.
    /// </summary>
    private static string AccountName(SecurityIdentifier? owner)
    {
        if (owner is null)
        {
            return "an unknown account";
        }

        Task<string> name = Task.Run(() =>
        {
            try
            {
                return owner.Translate(typeof(NTAccount)).Value;
            }
            catch (Exception ex) when (ex is SystemException and not OutOfMemoryException)
            {
                return owner.Value;
            }
        });
        return name.Wait(TimeSpan.FromSeconds(1)) ? name.Result : owner.Value;
    }

    /// <summary>One request, one answer, on a fresh connection.</summary>
    internal static async Task<byte[]> ExchangeAsync(byte[] message, TimeSpan timeout)
    {
        using NamedPipeClientStream pipe = ConnectTrusted();
        byte[] length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)message.Length);
        await WriteOrTimeoutAsync(pipe, length, timeout).ConfigureAwait(false);
        await WriteOrTimeoutAsync(pipe, message, timeout).ConfigureAwait(false);
        await FlushOrTimeoutAsync(pipe, timeout).ConfigureAwait(false);

        await ReadOrTimeoutAsync(pipe.ReadExactlyAsync(length).AsTask(), timeout).ConfigureAwait(false);
        uint size = BinaryPrimitives.ReadUInt32BigEndian(length);
        if (size > 256 * 1024)
        {
            throw new IOException("the SSH agent's answer is too large");
        }

        byte[] answer = new byte[size];
        await ReadOrTimeoutAsync(pipe.ReadExactlyAsync(answer).AsTask(), timeout).ConfigureAwait(false);
        return answer;
    }

    /// <summary>Waits for a pipe read; on expiry the pipe is disposed by the caller, which unblocks the read.</summary>
    private static async Task ReadOrTimeoutAsync(Task read, TimeSpan timeout)
    {
        try
        {
            await read.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = read.ContinueWith(
                task => { _ = task.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new SshConnectException($"the SSH agent did not answer within {timeout.TotalSeconds:0} s");
        }
    }

    /// <summary>
    /// Writes one request part with a deadline. A wedged agent that accepts the
    /// pipe but never reads would otherwise block the write before any read
    /// timeout could help; on expiry the caller's disposal closes the pipe.
    /// </summary>
    private static async Task WriteOrTimeoutAsync(Stream stream, byte[] data, TimeSpan timeout)
    {
        Task write = stream.WriteAsync(data).AsTask();
        try
        {
            await write.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = write.ContinueWith(
                task => { _ = task.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new SshConnectException($"the SSH agent did not answer within {timeout.TotalSeconds:0} s");
        }
    }

    private static async Task FlushOrTimeoutAsync(Stream stream, TimeSpan timeout)
    {
        Task flush = stream.FlushAsync();
        try
        {
            await flush.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = flush.ContinueWith(
                task => { _ = task.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new SshConnectException($"the SSH agent did not answer within {timeout.TotalSeconds:0} s");
        }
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
            uint length = UInt32();
            if (length > (uint)(data.Length - _position))
            {
                throw new SshConnectException("the SSH agent's answer is malformed");
            }

            byte[] value = data.AsSpan(_position, (int)length).ToArray();
            _position += (int)length;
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

        // A certificate's signature is the plain key's format: rsa-sha2-512-cert-v01 signs as rsa-sha2-512.
        public override byte[] Sign(byte[] data) => SshAgent.Sign(blob, data, flags, Name.Replace("-cert-v01@openssh.com", string.Empty, StringComparison.Ordinal));

        public override bool VerifySignature(byte[] data, byte[] signature) => false; // never asked of a user key
    }
}
