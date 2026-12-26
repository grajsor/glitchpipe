using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class PasteFilterTests
{
    [TestMethod]
    public void Large_pastes_need_confirmation()
    {
        Assert.IsFalse(PasteFilter.NeedsConfirmation(new string('x', 1024 * 1024 - 1)), "1 MiB − 1 byte");
        Assert.IsTrue(PasteFilter.NeedsConfirmation(new string('x', 1024 * 1024 + 1)), "1 MiB + 1 byte");
        Assert.IsFalse(PasteFilter.NeedsConfirmation(string.Join('\n', Enumerable.Repeat("x", 9_999))), "9,999 lines");
        Assert.IsTrue(PasteFilter.NeedsConfirmation(string.Join('\n', Enumerable.Repeat("x", 10_000))), "10,000 lines");
    }

    [TestMethod]
    public void The_size_is_reported_for_the_question()
    {
        (double mib, int lines) = PasteFilter.SizeOf("abc\ndef");
        Assert.AreEqual(7 / (1024.0 * 1024.0), mib, 0.0001);
        Assert.AreEqual(2, lines);
    }
}
