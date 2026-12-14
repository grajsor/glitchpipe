using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace Ssh.Tests;

/// <summary>
/// An SSH agent for tests on its own pipe (<see cref="PipePath"/>), holding
/// fixture keys and signing with them through SSH.NET. It records the flags
/// of every sign request. Never the user's agent.
/// </summary>
internal sealed class TestAgent : IDisposable
{
    private readonly List<PrivateKeyFile> _keys;
    private readonly string _name = $"fkshh-test-agent-{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    public TestAgent(params PrivateKeyFile[] keys)
    {
        _keys = [.. keys];
        // The first instance before the constructor returns: a client that
        // looks for the pipe at once (AgentKeyring.List) finds it.
        NamedPipeServerStream first = NewInstance();
        _serving = Task.Run(() => ServeAsync(first));
    }

    public string PipePath => $@"\\.\pipe\{_name}";

    /// <summary>Keys given with SSH_AGENTC_ADD_IDENTITY: their public blob and comment; listed after the fixture keys, never signing.</summary>
    public List<(byte[] Blob, string Comment)> Added { get; } = [];

    /// <summary>Every add message as it came, after its type byte.</summary>
    public List<byte[]> AddMessages { get; } = [];

    /// <summary>The algorithm each signature was made with, in order.</summary>
    public List<string> Signed { get; } = [];

    /// <summary>Misbehave: sign RSA requests with ssh-rsa (SHA-1) whatever was asked.</summary>
    public bool SignWithSha1 { get; init; }

    /// <summary>Misbehave: list one key whose length field is impossibly large.</summary>
    public bool Malformed { get; init; }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _serving.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Stopping.
        }

        _stop.Dispose();
        foreach (PrivateKeyFile key in _keys)
        {
            key.Dispose();
        }
    }

    private static byte[] Blob(PrivateKeyFile key) => key.HostKeyAlgorithms.First().Data;

    /// <summary>Accepts connections as real agents do: each served on its own, concurrently.</summary>
    private NamedPipeServerStream NewInstance() => new(
        _name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    private async Task ServeAsync(NamedPipeServerStream first)
    {
        NamedPipeServerStream? next = first;
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe = next ?? NewInstance();
            next = null;
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                await pipe.DisposeAsync();
                return;
            }

            _ = Task.Run(() => ServeConnectionAsync(pipe));
        }
    }

    /// <summary>Requests on one connection until the client closes it (OpenSSH lists, then signs, on one).</summary>
    private async Task ServeConnectionAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            try
            {
                byte[] length = new byte[4];
                while (await pipe.ReadAtLeastAsync(length, 4, throwOnEndOfStream: false, _stop.Token) == 4)
                {
                    byte[] request = new byte[BinaryPrimitives.ReadUInt32BigEndian(length)];
                    await pipe.ReadExactlyAsync(request, _stop.Token);
                    byte[] answer = Answer(request);
                    BinaryPrimitives.WriteUInt32BigEndian(length, (uint)answer.Length);
                    await pipe.WriteAsync(length, _stop.Token);
                    await pipe.WriteAsync(answer, _stop.Token);
                    await pipe.FlushAsync(_stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Stopping, or the client went away.
            }
        }
    }

    private byte[] Answer(byte[] request)
    {
        var answer = new MemoryStream();
        if (request[0] == 11 && Malformed)
        {
            answer.WriteByte(12);
            WriteUInt32(answer, 1);
            WriteUInt32(answer, uint.MaxValue);
            return answer.ToArray();
        }

        if (request[0] == 11)
        {
            lock (Added)
            {
                answer.WriteByte(12);
                WriteUInt32(answer, (uint)(_keys.Count + Added.Count));
                foreach (PrivateKeyFile key in _keys)
                {
                    WriteBytes(answer, Blob(key));
                    WriteBytes(answer, "fixture"u8.ToArray());
                }

                foreach ((byte[] blob, string comment) in Added)
                {
                    WriteBytes(answer, blob);
                    WriteBytes(answer, System.Text.Encoding.UTF8.GetBytes(comment));
                }
            }

            return answer.ToArray();
        }

        if (request[0] == 17)
        {
            // SSH_AGENTC_ADD_IDENTITY: the public blob is rebuilt from the
            // public fields, as an agent lists it (RSA: e before n).
            int position = 1;
            string type = System.Text.Encoding.ASCII.GetString(ReadBytes(request, ref position));
            var blob = new MemoryStream();
            WriteBytes(blob, System.Text.Encoding.ASCII.GetBytes(type));
            switch (type)
            {
                case "ssh-ed25519":
                    WriteBytes(blob, ReadBytes(request, ref position));
                    _ = ReadBytes(request, ref position);
                    break;
                case "ssh-rsa":
                    byte[] n = ReadBytes(request, ref position);
                    WriteBytes(blob, ReadBytes(request, ref position));
                    WriteBytes(blob, n);
                    for (int i = 0; i < 4; i++)
                    {
                        _ = ReadBytes(request, ref position);
                    }

                    break;
                default:
                    WriteBytes(blob, ReadBytes(request, ref position));
                    WriteBytes(blob, ReadBytes(request, ref position));
                    _ = ReadBytes(request, ref position);
                    break;
            }

            string comment = System.Text.Encoding.UTF8.GetString(ReadBytes(request, ref position));
            lock (Added)
            {
                AddMessages.Add(request[1..]);
                if (position == request.Length)
                {
                    // A key it has already takes the new comment, as OpenSSH's agent does.
                    _ = Added.RemoveAll(item => item.Blob.AsSpan().SequenceEqual(blob.ToArray()));
                    Added.Add((blob.ToArray(), comment));
                    answer.WriteByte(6);
                    return answer.ToArray();
                }
            }
        }

        if (request[0] == 18)
        {
            int position = 1;
            byte[] blob = ReadBytes(request, ref position);
            lock (Added)
            {
                if (Added.RemoveAll(item => item.Blob.AsSpan().SequenceEqual(blob)) > 0)
                {
                    answer.WriteByte(6);
                    return answer.ToArray();
                }
            }
        }

        if (request[0] == 13)
        {
            int position = 1;
            byte[] blob = ReadBytes(request, ref position);
            byte[] data = ReadBytes(request, ref position);
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(position, 4));
            PrivateKeyFile? key = _keys.FirstOrDefault(item => Blob(item).AsSpan().SequenceEqual(blob));
            HostAlgorithm? algorithm = key?.HostKeyAlgorithms.FirstOrDefault(item =>
                item.Data.AsSpan().SequenceEqual(blob) && (SignWithSha1 ? item.Name == "ssh-rsa" : Matches(item.Name, flags)));
            if (algorithm is not null)
            {
                lock (Signed)
                {
                    Signed.Add(algorithm.Name);
                }

                answer.WriteByte(14);
                WriteBytes(answer, algorithm.Sign(data));
                return answer.ToArray();
            }
        }

        answer.WriteByte(5); // SSH_AGENT_FAILURE
        return answer.ToArray();
    }

    /// <summary>SSH_AGENT_RSA_SHA2_512 (4) and _256 (2) choose the RSA hash; anything else is the key's own type.</summary>
    private static bool Matches(string name, uint flags) => (flags & 4) != 0
        ? name.StartsWith("rsa-sha2-512", StringComparison.Ordinal)
        : (flags & 2) != 0
            ? name.StartsWith("rsa-sha2-256", StringComparison.Ordinal)
            : !name.Contains("rsa", StringComparison.Ordinal);

    private static byte[] ReadBytes(byte[] data, ref int position)
    {
        int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        byte[] value = data.AsSpan(position + 4, length).ToArray();
        position += 4 + length;
        return value;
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
}
