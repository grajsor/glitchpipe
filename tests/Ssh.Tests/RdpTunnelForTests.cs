using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpTunnelForTests
{
    [TestMethod]
    public void A_tunnel_is_for_one_computer_through_one_jump_login()
    {
        RdpTunnelFor kept = For("pc", 3389, "hop", "me@hop:22");
        Assert.AreEqual(kept, For("pc", 3389, "hop", "me@hop:22"), "the same connection");
        Assert.AreNotEqual(kept, For("other", 3389, "hop", "me@hop:22"), "another computer");
        Assert.AreNotEqual(kept, For("pc", 3390, "hop", "me@hop:22"), "another port");
        Assert.AreNotEqual(kept, For("pc", 3389, "hop2", "me@hop:22"), "another jump host");
        Assert.AreNotEqual(kept, For("pc", 3389, "hop", "you@hop:22"), "another login on the jump host");
    }

    private static RdpTunnelFor For(string host, int port, string jump, string login) =>
        RdpTunnelFor.Of(new SavedSession { Name = "win", Host = host, Port = port, Jump = jump }, new JumpHost(jump, login, null!));
}
