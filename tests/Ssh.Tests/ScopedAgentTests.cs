using System.Buffers.Binary;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ScopedAgentTests
{
    private static readonly byte[] One = [1, 1, 1];
    private static readonly byte[] Two = [2, 2, 2];

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    private static byte[] Message(byte number, params byte[][] strings)
    {
        using var body = new MemoryStream();
        body.WriteByte(number);
        if (strings.Length > 0)
        {
            WriteUInt32(body, (uint)strings.Length / 2);
            foreach (byte[] value in strings)
            {
                WriteString(body, value);
            }
        }

        return Frame(body.ToArray());
    }

    private static byte[] IdentitiesResponse(params byte[][] blobsAndComments)
    {
        using var body = new MemoryStream();
        body.WriteByte(12);
        WriteUInt32(body, (uint)(blobsAndComments.Length / 2));
        foreach (byte[] value in blobsAndComments)
        {
            WriteString(body, value);
        }

        return body.ToArray();
    }

    private static byte[] SignRequest(byte[] blob, byte[] data = null!, uint flags = 0)
    {
        using var body = new MemoryStream();
        body.WriteByte(13);
        WriteString(body, blob);
        WriteString(body, data ?? [9, 9]);
        WriteUInt32(body, flags);
        return Frame(body.ToArray());
    }

    /// <summary>A public key blob whose type is <c>ssh-rsa</c>, then any key bytes.</summary>
    private static byte[] RsaBlob()
    {
        using var blob = new MemoryStream();
        WriteString(blob, Encoding.ASCII.GetBytes("ssh-rsa"));
        blob.Write([1, 2, 3]);
        return blob.ToArray();
    }

    /// <summary>An agent sign answer (SSH_AGENT_SIGN_RESPONSE) signing with <paramref name="kind"/>.</summary>
    private static byte[] SignResponse(string kind)
    {
        using var signature = new MemoryStream();
        WriteString(signature, Encoding.ASCII.GetBytes(kind));
        WriteString(signature, [1, 2]);
        using var answer = new MemoryStream();
        answer.WriteByte(14);
        WriteString(answer, signature.ToArray());
        return answer.ToArray();
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteString(Stream stream, byte[] value)
    {
        WriteUInt32(stream, (uint)value.Length);
        stream.Write(value);
    }

    private static byte[] ReadAnswer(ScopedAgentStream stream, int max = 4096)
    {
        // One answer per read (the stream's own contract), bounded so a helper
        // that never answers fails the test instead of hanging it (vetting
        // M-10).
        byte[] buffer = new byte[max];
        int count = stream.ReadAsync(buffer, 0, buffer.Length)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        if (count < 4)
        {
            return [];
        }

        int length = (int)BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(0, 4));
        return buffer.AsSpan(4, length).ToArray();
    }

    [TestMethod]
    public void Identities_are_filtered_to_the_allowed_blob()
    {
        int calls = 0;
        var stream = new ScopedAgentStream(
            [One],
            _ =>
            {
                calls++;
                return Task.FromResult(IdentitiesResponse(One, [7], Two, [8]));
            });

        stream.Write(Message(11));
        byte[] answer = ReadAnswer(stream);

        Assert.AreEqual(1, calls);
        Assert.AreEqual(12, answer[0]);
        Assert.AreEqual(1u, BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(1, 4)));
        Assert.IsTrue(answer.AsSpan(5).ToArray().AsSpan(4, 3).SequenceEqual(One));
    }

    [TestMethod]
    public void A_sign_for_the_allowed_blob_is_forwarded_unchanged()
    {
        byte[] answer = [14, 5, 5];
        int calls = 0;
        var stream = new ScopedAgentStream(
            [One],
            request =>
            {
                calls++;
                Assert.AreEqual(13, request[0]);
                return Task.FromResult(answer);
            });

        stream.Write(SignRequest(One));
        Assert.AreSequenceEqual(answer, ReadAnswer(stream));
        Assert.AreEqual(1, calls);

        byte[] rsa = RsaBlob();
        byte[] agentAnswer = SignResponse("rsa-sha2-512");
        int rsaCalls = 0;
        var scoped = new ScopedAgentStream([rsa], _ => { rsaCalls++; return Task.FromResult(agentAnswer); });

        scoped.Write(SignRequest(rsa, flags: 0));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(scoped), "an RSA sign without SHA-2 flags is refused");
        Assert.AreEqual(0, rsaCalls, "and never reaches the agent");

        scoped.Write(SignRequest(rsa, flags: 4));
        Assert.AreSequenceEqual(agentAnswer, ReadAnswer(scoped), "an rsa-sha2-512 request is signed");

        agentAnswer = SignResponse("ssh-rsa");
        scoped.Write(SignRequest(rsa, flags: 4));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(scoped), "an agent's SHA-1 answer is never passed on");

        agentAnswer = SignResponse("rsa-sha2-512");
        scoped.Write(SignRequest(rsa, flags: 2));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(scoped), "the answer must be the kind that was asked for");
    }

    [TestMethod]
    public void A_sign_for_another_blob_never_reaches_the_agent()
    {
        int calls = 0;
        var stream = new ScopedAgentStream(
            [One],
            _ =>
            {
                calls++;
                return Task.FromResult<byte[]>([14]);
            });

        stream.Write(SignRequest(Two));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream));
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    [DataRow(17)]
    [DataRow(18)]
    [DataRow(19)]
    [DataRow(22)]
    [DataRow(23)]
    [DataRow(25)]
    [DataRow(27)]
    [DataRow(200)]
    public void Other_agent_requests_are_refused_without_forwarding(int message)
    {
        int calls = 0;
        var stream = new ScopedAgentStream(
            [One],
            _ =>
            {
                calls++;
                return Task.FromResult<byte[]>([14]);
            });

        stream.Write(Frame([(byte)message]));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream));
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public void A_length_over_the_cap_ends_the_stream()
    {
        var stream = new ScopedAgentStream([One], _ => Task.FromResult<byte[]>([14]));
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, 256 * 1024 + 1);
        stream.Write(header);
        Assert.AreEqual(0, stream.Read(new byte[16], 0, 16));

        // Bytes that pile up past a channel's window while a sign question is
        // pending end the stream instead of growing without bound (vetting D-9).
        using var asked = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var pending = new ScopedAgentStream(
            [One],
            _ => Task.FromResult<byte[]>([14]),
            signRequested: null,
            ask: _ =>
            {
                asked.Set();
                return release.Wait(TimeSpan.FromSeconds(10));
            });
        pending.Write(SignRequest(One));
        Assert.IsTrue(asked.Wait(TimeSpan.FromSeconds(5)), "the sign question is pending");
        for (int i = 0; i < 200; i++)
        {
            pending.Write(Frame(new byte[4096]));
        }

        release.Set();
        Assert.AreEqual(0, pending.Read(new byte[16], 0, 16), "the incoming buffer is bounded");
    }

    [TestMethod]
    public void A_frame_split_over_three_writes_is_one_answer()
    {
        var stream = new ScopedAgentStream([One], _ => Task.FromResult(IdentitiesResponse(One, [])));
        byte[] frame = Message(11);
        stream.Write(frame.AsSpan(0, 2));
        stream.Write(frame.AsSpan(2, 3));
        stream.Write(frame.AsSpan(5));
        Assert.AreEqual(12, ReadAnswer(stream)[0]);
    }

    [TestMethod]
    public void Two_frames_in_one_write_are_answered_in_order()
    {
        var stream = new ScopedAgentStream(
            [One],
            request => Task.FromResult(request[0] == 11 ? IdentitiesResponse(One, []) : new byte[] { 14, 1 }));
        stream.Write([.. Message(11), .. SignRequest(One)]);

        Assert.AreEqual(12, ReadAnswer(stream)[0]);
        Assert.AreEqual(14, ReadAnswer(stream)[0]);
    }

    [TestMethod]
    public void An_empty_allowed_set_lists_no_keys_without_asking_the_agent()
    {
        int calls = 0;
        var stream = new ScopedAgentStream([], _ =>
        {
            calls++;
            return Task.FromResult<byte[]>([14]);
        });
        stream.Write(Message(11));
        byte[] answer = ReadAnswer(stream);
        Assert.AreEqual(12, answer[0]);
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(1, 4)));
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task A_pending_read_async_completes_on_an_answer_and_on_end()
    {
        var answer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new ScopedAgentStream([One], _ => answer.Task);
        byte[] buffer = new byte[64];
        Task<int> first = stream.ReadAsync(buffer, 0, buffer.Length);
        Assert.IsFalse(first.IsCompleted, "nothing is queued yet");
        stream.Write(SignRequest(One));
        answer.SetResult([14, 7]);
        int count = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(count >= 4);
        Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(0, 4)));
        Assert.AreSequenceEqual(new byte[] { 14, 7 }, buffer.AsSpan(4, 2).ToArray());

        Task<int> second = stream.ReadAsync(new byte[16], 0, 16);
        Assert.IsFalse(second.IsCompleted, "the next read waits for an answer");
        stream.Dispose();
        Assert.AreEqual(0, await second.WaitAsync(TimeSpan.FromSeconds(5)), "the end releases the read");

        using var quiet = new ScopedAgentStream([One], _ => Task.FromResult<byte[]>([5]));
        using var stop = new CancellationTokenSource();
        Task<int> third = quiet.ReadAsync(new byte[16], 0, 16, stop.Token);
        Assert.IsFalse(third.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await third.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// SSH.NET hands the server's agent requests to this stream from the
    /// connection's receive thread. Waiting there for the agent (a key that
    /// asks for confirmation, a hardware key waiting for a touch, a wedged
    /// agent) froze the whole session: terminal output, keepalives and every
    /// other channel, for up to the 60 s agent timeout.
    /// </summary>
    [TestMethod]
    public void A_slow_agent_does_not_hold_up_the_writer()
    {
        var agent = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new ScopedAgentStream([One], _ => agent.Task);
        // A dedicated thread and a 1 s budget: the path hands work to the pool,
        // and a starved pool is not the regression this guards (vetting M-12).
        Exception? error = null;
        var writer = new Thread(() =>
        {
            try
            {
                stream.Write(SignRequest(One));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        writer.Start();
        bool returned = writer.Join(TimeSpan.FromSeconds(1));

        agent.SetResult([14, 7]); // let a stuck writer go either way
        Assert.IsTrue(returned, "Write waited for the agent's answer");
        Assert.IsNull(error);
        Assert.AreSequenceEqual(new byte[] { 14, 7 }, ReadAnswer(stream));
    }

    [TestMethod]
    public void An_agent_error_becomes_failure()
    {
        var stream = new ScopedAgentStream([One], _ => throw new IOException("agent gone"));
        stream.Write(SignRequest(One));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream));
    }

    /// <summary>
    /// The "every key" channel while each signature is asked about (PLAN.md
    /// 3.10). SSH.NET's pump is already waiting in a read when the server's
    /// request arrives, as in the real channel, so a refusal must reach that
    /// waiting read; the question runs off the writer's thread.
    /// </summary>
    [TestMethod]
    public async Task A_refused_signature_answers_failure_and_never_reaches_the_agent()
    {
        var sent = new List<byte[]>();
        int counted = 0;
        int asked = 0;
        // Not the thread's number: the thread that wrote can end at the await below, and its number go to the one that asks.
        using var writing = new ThreadLocal<bool>();
        bool askedByWriter = false;
        bool allow = false;
        var stream = ScopedAgentStream.EveryKey(
            request =>
            {
                sent.Add(request);
                return Task.FromResult<byte[]>([14, 9, 9]);
            },
            () => counted++,
            _ =>
            {
                asked++;
                askedByWriter |= writing.Value;
                return allow;
            });

        byte[] buffer = new byte[64];
        Task<int> pending = stream.ReadAsync(buffer, 0, buffer.Length);
        writing.Value = true;
        stream.Write(SignRequest(Two));
        writing.Value = false;
        int read = await pending.WaitAsync(TimeSpan.FromSeconds(5)); // the waiting read gets the refusal
        Assert.AreSequenceEqual(Frame([5]), buffer.AsSpan(0, read).ToArray(), "the five-byte failure answer");
        Assert.AreEqual(0, sent.Count, "nothing reaches the agent");
        Assert.AreEqual(1, counted, "the request is counted as before");
        Assert.AreEqual(1, asked, "the question is asked once");
        Assert.IsFalse(askedByWriter, "the question is asked off the writer's thread");

        // Allowed: the request reaches the agent unchanged, any key, and so does
        // a list request.
        allow = true;
        byte[] request = SignRequest(Two);
        stream.Write(request);
        Assert.AreSequenceEqual(new byte[] { 14, 9, 9 }, ReadAnswer(stream), "the agent's answer");
        stream.Write(Message(11));
        Assert.AreSequenceEqual(new byte[] { 14, 9, 9 }, ReadAnswer(stream), "a list request is passed on");
        Assert.AreEqual(2, sent.Count, "both reached the agent");
        Assert.AreSequenceEqual(request.AsSpan(4).ToArray(), sent[0], "the sign request unchanged");
        Assert.AreSequenceEqual(new byte[] { 11 }, sent[1], "the list request unchanged");

        // Nothing else does: a server could empty the user's agent, lock it or put a key of its own in it.
        foreach (byte type in new byte[] { 17, 18, 19, 20, 21, 22, 23, 25, 26, 27 })
        {
            stream.Write(Message(type));
            Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), $"request {type} is refused");
        }

        Assert.AreEqual(2, sent.Count, "no request to add, remove or lock reaches the agent");
    }

    [TestMethod]
    public void A_request_the_channel_refuses_is_never_asked_about()
    {
        byte[] rsa = RsaBlob();
        int calls = 0, asked = 0, counted = 0;
        var stream = new ScopedAgentStream(
            [One, rsa],
            _ => { calls++; return Task.FromResult<byte[]>([14, 9, 9]); },
            () => counted++,
            _ => { asked++; return true; });

        stream.Write(SignRequest(Two));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "another key is refused");
        stream.Write(SignRequest(rsa, flags: 0));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "an RSA sign without SHA-2 flags is refused");
        Assert.AreEqual(0, asked, "neither is asked about");
        Assert.AreEqual(0, calls, "neither reaches the agent");
        Assert.AreEqual(2, counted, "both are counted");

        stream.Write(SignRequest(One));
        Assert.AreSequenceEqual(new byte[] { 14, 9, 9 }, ReadAnswer(stream), "the session's key is signed");
        Assert.AreEqual(1, asked, "after one question");
    }

    [TestMethod]
    public void Every_key_signs_rsa_only_with_sha2()
    {
        byte[] rsa = RsaBlob();
        byte[] agentAnswer = SignResponse("rsa-sha2-512");
        int calls = 0, asked = 0;
        var stream = ScopedAgentStream.EveryKey(
            _ => { calls++; return Task.FromResult(agentAnswer); },
            null,
            _ => { asked++; return true; });

        stream.Write(SignRequest(rsa, flags: 0));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "an RSA sign without SHA-2 flags is refused");
        stream.Write(Frame([13, 0, 0, 0, 9]));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "a malformed sign request is refused");
        stream.Write(Frame([13]));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "a bare sign request is refused");
        Assert.AreEqual(0, calls, "neither reaches the agent");
        Assert.AreEqual(0, asked, "nor is asked about");

        stream.Write(SignRequest(rsa, flags: 4));
        Assert.AreSequenceEqual(agentAnswer, ReadAnswer(stream), "an rsa-sha2-512 request is signed");
        agentAnswer = SignResponse("ssh-rsa");
        stream.Write(SignRequest(rsa, flags: 4));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "an agent's SHA-1 answer is never passed on");
        agentAnswer = SignResponse("rsa-sha2-512");
        stream.Write(SignRequest(rsa, flags: 2));
        Assert.AreSequenceEqual(new byte[] { 5 }, ReadAnswer(stream), "the answer must be the kind that was asked for");
    }
}