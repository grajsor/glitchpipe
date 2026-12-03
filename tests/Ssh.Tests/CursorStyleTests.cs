using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The cursor's DECSCUSR sequences (PLAN.md 5): block 1/2, underline 3/4,
/// bar 5/6 for blinking/steady; reduced motion always means steady.
/// </summary>
[TestClass]
public sealed class CursorStyleTests
{
    [TestMethod]
    public void Each_shape_and_blink_has_its_decscusr_sequence()
    {
        Assert.AreEqual("\u001b[1 q", CursorStyles.CursorSequence(CursorShape.Block, blink: true, animations: true));
        Assert.AreEqual("\u001b[2 q", CursorStyles.CursorSequence(CursorShape.Block, blink: false, animations: true));
        Assert.AreEqual("\u001b[3 q", CursorStyles.CursorSequence(CursorShape.Underline, blink: true, animations: true));
        Assert.AreEqual("\u001b[4 q", CursorStyles.CursorSequence(CursorShape.Underline, blink: false, animations: true));
        Assert.AreEqual("\u001b[5 q", CursorStyles.CursorSequence(CursorShape.Bar, blink: true, animations: true));
        Assert.AreEqual("\u001b[6 q", CursorStyles.CursorSequence(CursorShape.Bar, blink: false, animations: true));
    }

    [TestMethod]
    public void Reduced_motion_means_steady_for_every_shape()
    {
        Assert.AreEqual("\u001b[2 q", CursorStyles.CursorSequence(CursorShape.Block, blink: true, animations: false));
        Assert.AreEqual("\u001b[4 q", CursorStyles.CursorSequence(CursorShape.Underline, blink: true, animations: false));
        Assert.AreEqual("\u001b[6 q", CursorStyles.CursorSequence(CursorShape.Bar, blink: true, animations: false));
    }
}
