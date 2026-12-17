using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class AppVersionTests
{
    [TestMethod]
    [DataRow("261129.1", "v261129.1")]
    [DataRow("261129.1+abc", "v261129.1")]
    [DataRow("0.1.0+413628f0123456789", "dev 413628f")]
    [DataRow("0.1.0", "dev")]
    [DataRow(null, "dev")]
    public void Label_is_the_release_or_the_commit(string? informational, string expected)
    {
        Assert.AreEqual(expected, AppVersion.Label(informational));
    }

    [TestMethod]
    [DataRow(-30, "built just now", 91)]
    [DataRow(0, "built just now", 61)]
    [DataRow(59, "built just now", 2)]
    [DataRow(60, "built 1 min ago", 61)]
    [DataRow(59 * 60 + 30, "built 59 min ago", 31)]
    [DataRow(3600, "built 1 h ago", 3601)]
    [DataRow(47 * 3600 + 3599, "built 47 h ago", 2)]
    [DataRow(48 * 3600, "built 2 d ago", 86401)]
    [DataRow(3 * 86400 + 10, "built 3 d ago", 86391)]
    public void Age_and_its_next_change(int seconds, string expected, int nextChangeSeconds)
    {
        TimeSpan age = TimeSpan.FromSeconds(seconds);
        Assert.AreEqual(expected, AppVersion.Age(age));
        Assert.AreEqual(TimeSpan.FromSeconds(nextChangeSeconds), AppVersion.UntilAgeChanges(age));
    }
}
