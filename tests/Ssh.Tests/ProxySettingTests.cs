using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ProxySettingTests
{
    [TestMethod]
    [DataRow("socks5://proxy.lan:1080", ProxyTypes.Socks5, "proxy.lan", 1080, "")]
    [DataRow("SOCKS4://10.0.0.1:1080/", ProxyTypes.Socks4, "10.0.0.1", 1080, "")]
    [DataRow("http://bmr@proxy.corp:3128", ProxyTypes.Http, "proxy.corp", 3128, "bmr")]
    [DataRow("  socks5://[::1]:1080  ", ProxyTypes.Socks5, "::1", 1080, "")]
    public void Proxies_parse(string text, ProxyTypes kind, string host, int port, string user)
    {
        Assert.IsTrue(ProxySetting.TryParse(text, out ProxySetting? proxy, out string error), error);
        Assert.AreEqual(new ProxySetting(kind, host, port, user), proxy);
        Assert.IsTrue(ProxySetting.TryParse(proxy!.ToString(), out ProxySetting? again, out _), proxy.ToString());
        Assert.AreEqual(proxy, again, "ToString parses back");
    }

    [TestMethod]
    public void Empty_is_no_proxy_and_valid()
    {
        Assert.IsTrue(ProxySetting.TryParse("  ", out ProxySetting? proxy, out string error));
        Assert.IsNull(proxy);
        Assert.AreEqual(string.Empty, error);
    }

    [TestMethod]
    [DataRow("proxy.lan:1080")]
    [DataRow("ftp://proxy.lan:21")]
    [DataRow("socks5://proxy.lan")]
    [DataRow("socks5://proxy.lan:0")]
    [DataRow("socks5://proxy.lan:70000")]
    [DataRow("http://user:password@proxy.lan:3128")]
    [DataRow("http://@proxy.lan:3128")]
    [DataRow("socks5://pro xy:1080")]
    [DataRow("socks5://::1:1080")]
    [DataRow("socks5://proxy.lan:1080\u001b")]
    public void Bad_proxies_are_refused_and_a_password_never_goes_in_the_url(string text)
    {
        Assert.IsFalse(ProxySetting.TryParse(text, out _, out string error), text);
        StringAssert.StartsWith(error, "proxy: ");
    }

    [TestMethod]
    public void Display_and_credential_name()
    {
        Assert.IsTrue(ProxySetting.TryParse("http://bmr@[fe80::1]:3128", out ProxySetting? proxy, out _));
        Assert.AreEqual("http [fe80::1]:3128", proxy!.Display);
        Assert.AreEqual("proxy:bmr@[fe80::1]:3128", proxy.CredentialTarget);
    }
}
