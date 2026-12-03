using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class CopyReportTests
{
    [TestMethod]
    public void The_summary()
    {
        Assert.AreEqual("3 copied", new CopyReport(3, None(), None(), false).Summary);
        Assert.AreEqual(
            "2 skipped (already there)",
            new CopyReport(0, Problems(("a.txt", "already there"), ("b.txt", "already there")), None(), false).Summary);
        Assert.AreEqual(
            "1 failed: x.bin: permission denied",
            new CopyReport(0, None(), Problems(("x.bin", "permission denied")), false).Summary);
        Assert.AreEqual("stopped", new CopyReport(0, None(), None(), true).Summary);
        Assert.AreEqual(
            "3 copied · 2 skipped (already there) · 1 failed: x.bin: permission denied · stopped",
            new CopyReport(
                3,
                Problems(("a.txt", "already there"), ("b.txt", "already there")),
                Problems(("x.bin", "permission denied")),
                true).Summary);
    }

    private static CopyProblem[] None() => [];

    private static List<CopyProblem> Problems(params (string Name, string Reason)[] problems) =>
        problems.Select(problem => new CopyProblem(problem.Name, problem.Reason)).ToList();
}
