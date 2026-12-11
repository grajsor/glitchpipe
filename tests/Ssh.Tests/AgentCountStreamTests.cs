using System.Buffers.Binary;
using System.IO;
using Ssh.App;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class AgentCountStreamTests
{
    private static readonly byte[] AgentFailure = [0, 0, 0, 1, 5];

    [TestMethod]
    public void A_refused_signature_answers_failure_and_never_reaches_the_agent()
    {
        byte[] frame = SignRequest();
        using var agent = new MemoryStream();
        int counted = 0;
        var asked = new List<SignQuestion>();
        using var stream = new AgentCountStream(
            agent,
            () => counted++,
            question =>
            {
                asked.Add(question);
                return false;
            });

        // Split across two writes: the frame is withheld as a whole.
        stream.Write(frame, 0, 7);
        stream.Write(frame, 7, frame.Length - 7);
        Assert.AreEqual(0L, agent.Length, "nothing reaches the agent");
        Assert.AreEqual(1, counted, "the request is counted as before");
        Assert.AreEqual(1, asked.Count, "the question is asked once");

        byte[] failure = new byte[5];
        Assert.AreEqual(5, stream.Read(failure, 0, failure.Length), "the next read is the five-byte answer");
        CollectionAssert.AreEqual(AgentFailure, failure, "the five-byte failure answer");

        using var allowed = new MemoryStream();
        using var passThrough = new AgentCountStream(allowed, () => { }, _ => true);
        passThrough.Write(frame, 0, frame.Length);
        CollectionAssert.AreEqual(frame, allowed.ToArray(), "an allowed request reaches the agent unchanged");
    }

    /// <summary>A complete sign request: type 13, a three-byte key blob, data and flags.</summary>
    private static byte[] SignRequest()
    {
        byte[] body = [13, 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }
}
