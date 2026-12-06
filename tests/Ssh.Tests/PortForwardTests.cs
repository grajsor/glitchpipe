using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class PortForwardTests
{
    [TestMethod]
    [DataRow("L 8080:localhost:80", ForwardKind.Local, "127.0.0.1", 8080, "localhost", 80)]
    [DataRow("l 0.0.0.0:8080:db.lan:5432", ForwardKind.Local, "0.0.0.0", 8080, "db.lan", 5432)]
    [DataRow("R 9000:127.0.0.1:22", ForwardKind.Remote, "127.0.0.1", 9000, "127.0.0.1", 22)]
    [DataRow("R 0.0.0.0:9000:localhost:22", ForwardKind.Remote, "0.0.0.0", 9000, "localhost", 22)]
    [DataRow("D 1080", ForwardKind.Dynamic, "127.0.0.1", 1080, "", 0)]
    [DataRow("D [::1]:1080", ForwardKind.Dynamic, "::1", 1080, "", 0)]
    [DataRow("  L [::1]:8080:[fe80::1]:80  ", ForwardKind.Local, "::1", 8080, "fe80::1", 80)]
    public void Forwards_parse_as_openssh_writes_them(string line, ForwardKind kind, string bind, int port, string host, int hostPort)
    {
        Assert.IsTrue(PortForward.TryParse(line, out PortForward? forward), line);
        Assert.AreEqual(new PortForward(kind, bind, port, host, hostPort), forward);
        Assert.IsTrue(PortForward.TryParse(forward.ToString(), out PortForward? again), forward.ToString());
        Assert.AreEqual(forward, again, "ToString parses back");
    }

    [TestMethod]
    [DataRow("X 1:a:2")]
    [DataRow("L 8080")]
    [DataRow("L8080:a:80")]
    [DataRow("L 0:a:80")]
    [DataRow("L 70000:a:80")]
    [DataRow("L 8080:a:")]
    [DataRow("L 8080:a b:80")]
    [DataRow("D")]
    [DataRow("D a:b:1080")]
    [DataRow("L [::1:8080:a:80")]
    [DataRow("R 9000:user@host:22")]
    [DataRow("L 8080:a:80\u001b")]
    public void Bad_forwards_are_refused(string line)
    {
        Assert.IsFalse(PortForward.TryParse(line, out _), line);
        Assert.IsFalse(PortForward.TryParseAll(line, out _, out string error), line);
        StringAssert.StartsWith(error, "forward: ");
    }

    [TestMethod]
    [DataRow("L 4096:127.0.0.1:4096", "localhost:4096 here → 127.0.0.1:4096 on BUILD_VM_HOST")]
    [DataRow("L 0.0.0.0:8080:intranet:80", "port 8080 here, open to your network → intranet:80, reached from BUILD_VM_HOST")]
    [DataRow("L 8080:localhost:80", "localhost:8080 here → localhost:80 on BUILD_VM_HOST")]
    [DataRow("R 4096:127.0.0.1:4096", "localhost:4096 on BUILD_VM_HOST → 127.0.0.1:4096 here")]
    [DataRow("R 0.0.0.0:4096:127.0.0.1:4096", "port 4096 on BUILD_VM_HOST, open to its network → 127.0.0.1:4096 here")]
    [DataRow("R 9000:build.lan:22", "localhost:9000 on BUILD_VM_HOST → build.lan:22, reached from here")]
    [DataRow("D 1080", "SOCKS proxy at localhost:1080 here, out through BUILD_VM_HOST")]
    [DataRow("D 0.0.0.0:1080", "SOCKS proxy at port 1080 here, open to your network, out through BUILD_VM_HOST")]
    [DataRow("L [::1]:8080:[::1]:80", "localhost:8080 here → [::1]:80 on BUILD_VM_HOST")]
    public void Describe_reads_each_forward_in_plain_words(string line, string expected)
    {
        Assert.IsTrue(PortForward.TryParse(line, out PortForward? forward), line);
        Assert.AreEqual(expected, forward.Describe("BUILD_VM_HOST"));
    }

    [TestMethod]
    public void Display_names_a_bind_that_is_not_the_loopback_default()
    {
        Assert.AreEqual("L 8080", new PortForward(ForwardKind.Local, "127.0.0.1", 8080, "host", 80).Display);
        Assert.AreEqual("L 127.0.0.2:8080", new PortForward(ForwardKind.Local, "127.0.0.2", 8080, "host", 80).Display);
        Assert.AreEqual("L 0.0.0.0:8080", new PortForward(ForwardKind.Local, "0.0.0.0", 8080, "host", 80).Display);
        Assert.AreEqual("R 0.0.0.0:9000", new PortForward(ForwardKind.Remote, "0.0.0.0", 9000, "host", 80).Display);
        Assert.AreEqual("D [::]:1080", new PortForward(ForwardKind.Dynamic, "::", 1080).Display);
        Assert.AreEqual("http://localhost:8080/", new PortForward(ForwardKind.Local, "127.0.0.1", 8080, "web", 80).OpenUrl);
        Assert.AreEqual("http://localhost:8080/", new PortForward(ForwardKind.Local, "0.0.0.0", 8080, "web", 80).OpenUrl, "a wildcard bind opens here");
        Assert.AreEqual("http://192.168.1.5:8080/", new PortForward(ForwardKind.Local, "192.168.1.5", 8080, "web", 80).OpenUrl, "a forward bound to one address opens that address");
        Assert.AreEqual("http://[fe80::1]:8080/", new PortForward(ForwardKind.Local, "fe80::1", 8080, "web", 80).OpenUrl);
    }

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("127.1.2.3")]
    [DataRow("::1")]
    [DataRow("localhost")]
    public void Loopback_binds_are_recognised(string bind) => Assert.IsTrue(PortForward.IsLoopback(bind), bind);

    [TestMethod]
    [DataRow("0.0.0.0")]
    [DataRow("::")]
    [DataRow("192.168.0.8")]
    [DataRow("192.0.2.1")]
    public void Non_loopback_binds_are_recognised(string bind) => Assert.IsFalse(PortForward.IsLoopback(bind), bind);

    [TestMethod]
    public void A_list_ignores_blank_lines_and_has_a_limit()
    {
        Assert.IsTrue(PortForward.TryParseAll("L 8080:a:80\r\n\n   \nD 1080\n", out IReadOnlyList<PortForward> forwards, out _));
        Assert.AreEqual("L 8080,D 1080", string.Join(",", forwards.Select(forward => forward.Display)));

        string many = string.Join('\n', Enumerable.Range(1, 33).Select(i => $"D {1000 + i}"));
        Assert.IsFalse(PortForward.TryParseAll(many, out _, out string error));
        Assert.AreEqual("forward: at most 32", error);
    }
}
