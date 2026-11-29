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
}
