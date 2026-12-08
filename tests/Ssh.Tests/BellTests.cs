using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class BellTests
{
    [TestMethod]
    public void The_bell_tone_follows_its_settings()
    {
        Assert.AreEqual(44 + (44100 * 120 / 1000 * 2), BellSignal.Tone(800, 120).Length, "the default length");
        Assert.AreEqual(44 + (44100 * 300 / 1000 * 2), BellSignal.Tone(440, 300).Length, "the length follows its setting");

        Assert.AreEqual(2 * 440 * 300 / 1000.0, SignChanges(BellSignal.Tone(440, 300)), 3.0, "the pitch follows its setting");
        Assert.AreEqual(2 * 2000 * 120 / 1000.0, SignChanges(BellSignal.Tone(2000, 120)), 3.0, "a higher pitch");

        byte[] fourForty = BellSignal.Tone(440, 300);
        Assert.AreSame(fourForty, BellSignal.Tone(440, 300), "the same pair is built once");
        Assert.AreNotSame(fourForty, BellSignal.Tone(800, 120), "a new pair builds a new tone");
    }

    private static int SignChanges(byte[] wav)
    {
        int changes = 0;
        int previous = 0;
        for (int offset = 44; offset + 1 < wav.Length; offset += 2)
        {
            int sign = Math.Sign(BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(offset)));
            if (sign != 0 && previous != 0 && sign != previous)
            {
                changes++;
            }

            if (sign != 0)
            {
                previous = sign;
            }
        }

        return changes;
    }
}
