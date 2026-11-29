using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class LinkOpenerTests
{
    [TestMethod]
    [DataRow("https://example.com/x", true)]
    [DataRow("HTTP://EXAMPLE.COM", true)]
    [DataRow("file:///C:/x", false)]
    [DataRow(@"\\host\share", false)]
    [DataRow("javascript:alert(1)", false)]
    [DataRow("ms-settings:", false)]
    [DataRow("mailto:a@b", false)]
    [DataRow("example.com", false)]
    [DataRow("http:relative", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void Only_absolute_http_and_https_open(string? uri, bool openable)
    {
        Assert.AreEqual(openable, LinkOpener.IsOpenable(uri));
    }
}
