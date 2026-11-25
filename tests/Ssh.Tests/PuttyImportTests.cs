using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class PuttyImportTests
{
    private static ImportCandidate Parse(params (string Name, object? Value)[] values) =>
        PuttyImport.Parse("s", values.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

    [TestMethod]
    public void A_full_session_maps_every_setting()
    {
        ImportCandidate candidate = Parse(
            ("Protocol", "ssh"),
            ("HostName", "web.lan"),
            ("PortNumber", 2200),
            ("UserName", "deploy"),
            ("PublicKeyFile", @"C:\keys\web.ppk"),
            ("TerminalType", "xterm-256color"),
            ("PingIntervalSecs", 25),
            ("Compression", 1),
            ("AgentFwd", 1),
            ("X11Forward", 1),
            ("X11Display", "localhost:1"),
            ("Environment", "LANG\tC,TZ\tUTC"),
            ("PortForwardings", "L8080=localhost:80,4R2222=localhost:22,D1080"),
            ("ProxyMethod", 2),
            ("ProxyHost", "proxy.lan"),
            ("ProxyPort", 1081),
            ("ProxyUsername", "px"));
        SavedSession session = candidate.Session;
        Assert.IsNull(candidate.Refusal);
        Assert.AreEqual(0, candidate.Notes.Count, string.Join(" · ", candidate.Notes));
        Assert.AreEqual("web.lan", session.Host);
        Assert.AreEqual(2200, session.Port);
        Assert.AreEqual("deploy", session.User);
        Assert.IsFalse(session.AskUser);
        Assert.AreEqual(SavedSessionAuth.Key, session.Auth);
        Assert.AreEqual(@"C:\keys\web.ppk", session.KeyPath);
        Assert.AreEqual("xterm-256color", session.Terminal);
        Assert.AreEqual(25, session.KeepAlive);
        Assert.IsTrue(session.Compression);
        Assert.IsTrue(session.ForwardAgent);
        Assert.AreEqual("localhost:1", session.X11);
        Assert.AreEqual("LANG=C\nTZ=UTC", session.Environment);
        Assert.AreEqual("L 8080:localhost:80\nR 2222:localhost:22\nD 1080", session.Forwards);
        Assert.AreEqual("socks5://px@proxy.lan:1081", session.Proxy);
        Assert.IsTrue(SavedSession.TryValidate(session, out string error), error);
    }

    [TestMethod]
    public void PuTTY_defaults_become_the_apps_defaults()
    {
        SavedSession session = Parse(("Protocol", "ssh"), ("HostName", "nas.lan")).Session;
        Assert.AreEqual(22, session.Port);
        Assert.AreEqual(string.Empty, session.User);
        Assert.IsTrue(session.AskUser, "no user: PuTTY asks login as, so does the app");
        Assert.AreEqual(SavedSessionAuth.Password, session.Auth, "no key file: a password");
        Assert.AreEqual("xterm", session.Terminal, "PuTTY's default terminal type");
        Assert.IsNull(session.KeepAlive, "PuTTY's 0 is the app's default");
        Assert.IsNull(session.Compression);
        Assert.AreEqual(string.Empty, session.Proxy + session.Forwards + session.Environment + session.X11);
    }

    [TestMethod]
    public void A_user_in_the_host_box_is_split_off()
    {
        SavedSession session = Parse(("HostName", "root@db.lan")).Session;
        Assert.AreEqual("db.lan", session.Host);
        Assert.AreEqual("root", session.User);
    }

    [TestMethod]
    public void Other_protocols_and_empty_hosts_are_refused()
    {
        Assert.AreEqual("telnet session, not ssh", Parse(("Protocol", "telnet"), ("HostName", "x.lan")).Refusal);
        Assert.AreEqual("serial session, not ssh", Parse(("Protocol", "serial")).Refusal);
        Assert.AreEqual("no host name", Parse(("Protocol", "ssh")).Refusal);
    }

    [TestMethod]
    public void What_cannot_come_across_is_noted()
    {
        ImportCandidate candidate = Parse(
            ("HostName", "x.lan"),
            ("TerminalType", "vt100"),
            ("ProxyMethod", 5),
            ("ProxyHost", "cmd"),
            ("PortForwardings", "L8080=localhost:80,Xbogus"));
        Assert.AreEqual(TerminalTypes.Default, candidate.Session.Terminal);
        Assert.AreEqual("L 8080:localhost:80", candidate.Session.Forwards, "the good forward stays");
        string notes = string.Join(" · ", candidate.Notes);
        StringAssert.Contains(notes, "terminal vt100 is not offered");
        StringAssert.Contains(notes, "local proxy command not imported");
        StringAssert.Contains(notes, "forward Xbogus not imported");
    }

    [TestMethod]
    public void Escaped_commas_stay_in_values_and_keepalive_is_capped()
    {
        SavedSession session = Parse(("HostName", "x.lan"), ("Environment", @"GREETING	a\,b"), ("PingIntervalSecs", 99999)).Session;
        Assert.AreEqual("GREETING=a,b", session.Environment);
        Assert.AreEqual(AppSettings.MaxKeepAlive, session.KeepAlive);
    }

    [TestMethod]
    public void Load_reads_the_registry_and_skips_default_settings()
    {
        string key = $@"Software\fkshh-test\putty-{Guid.NewGuid():N}";
        string? previous = Environment.GetEnvironmentVariable("SSH_PUTTY_SESSIONS");
        try
        {
            using (Microsoft.Win32.RegistryKey root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key))
            {
                using (Microsoft.Win32.RegistryKey web = root.CreateSubKey("my%20web"))
                {
                    web.SetValue("Protocol", "ssh");
                    web.SetValue("HostName", "web.lan");
                    web.SetValue("PortNumber", 2200, Microsoft.Win32.RegistryValueKind.DWord);
                    web.SetValue("UserName", "deploy");
                }

                using (Microsoft.Win32.RegistryKey defaults = root.CreateSubKey("Default%20Settings"))
                {
                    defaults.SetValue("HostName", "");
                }
            }

            Environment.SetEnvironmentVariable("SSH_PUTTY_SESSIONS", key);
            ImportResult result = PuttyImport.Load();
            ImportCandidate web2 = result.Candidates.Single();
            Assert.AreEqual("my web", web2.Session.Name);
            Assert.AreEqual(2200, web2.Session.Port);
            Assert.AreEqual("deploy", web2.Session.User);

            Environment.SetEnvironmentVariable("SSH_PUTTY_SESSIONS", key + @"\missing");
            Assert.AreEqual("no PuTTY sessions found", PuttyImport.Load().Notes.Single());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_PUTTY_SESSIONS", previous);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            using (Microsoft.Win32.RegistryKey? parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\fkshh-test"))
            {
                if (parent is { SubKeyCount: 0, ValueCount: 0 })
                {
                    parent.Dispose();
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\fkshh-test", throwOnMissingSubKey: false);
                }
            }
        }
    }

    [TestMethod]
    public void Session_names_are_unescaped()
    {
        Assert.AreEqual("my server", PuttyImport.DecodeName("my%20server"));
        Assert.AreEqual("work/db", PuttyImport.DecodeName("work%2Fdb"));
        Assert.AreEqual("100%", PuttyImport.DecodeName("100%"), "a stray % is kept");
    }
}
