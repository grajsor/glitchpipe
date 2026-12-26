using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SessionValidationTests
{
    private static SavedSession Rdp() => new()
    {
        Name = "dc",
        Host = "dc.lan",
        Port = SavedSession.DefaultRdpPort,
        User = @"CORP\bmr",
        Auth = SavedSessionAuth.Password,
        Protocol = SessionProtocol.Rdp,
    };

    [TestMethod]
    public void Enum_values_must_be_named_values()
    {
        SavedSession ssh = new() { Name = "web", Host = "web.lan" };
        Assert.IsTrue(SavedSession.TryValidate(ssh, out _));
        Assert.IsFalse(SavedSession.TryValidate(ssh with { Auth = (SavedSessionAuth)7 }, out string error));
        Assert.AreEqual("auth must be key, password, kerberos or agent", error);
        Assert.IsFalse(SavedSession.TryValidate(ssh with { Protocol = (SessionProtocol)7 }, out error));
        Assert.AreEqual("protocol must be ssh or rdp", error);
        Assert.IsFalse(SavedSession.TryValidate(Rdp() with { Rdp = new RdpSettings { Audio = (RdpAudio)7 } }, out error));
        Assert.AreEqual("rdp audio must be here, remote or off", error);
        Assert.IsFalse(SavedSession.TryValidate(Rdp() with { Rdp = new RdpSettings { Keys = (RdpKeys)7 } }, out error));
        Assert.AreEqual("rdp keys must be here, remote or fullScreen", error);

        string path = Path.Combine(Path.GetTempPath(), "ssh-enum-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """{ "version": 5, "sessions": [ { "name": "web", "host": "web.lan", "auth": 7 } ] }""");
            SavedSessionLoadResult loaded = new SavedSessionStore(path).Load();
            Assert.AreEqual(Path.GetFileName(path) + ": session 1 (web): auth must be key, password, kerberos or agent", loaded.Error, "a number is not a value");
            Assert.AreEqual(0, loaded.Sessions.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void Rdp_sessions_log_in_with_a_password()
    {
        Assert.IsFalse(SavedSession.TryValidate(Rdp() with { Auth = SavedSessionAuth.Key }, out string error));
        Assert.AreEqual("rdp sessions log in with a password", error);
        Assert.IsTrue(SavedSession.TryValidate(Rdp(), out _));
    }

    [TestMethod]
    [DataRow("terminal")]
    [DataRow("forwards")]
    [DataRow("proxy")]
    [DataRow("x11")]
    [DataRow("agent forwarding")]
    [DataRow("environment")]
    [DataRow("key path")]
    [DataRow("kerberos delegation")]
    [DataRow("keepalive")]
    [DataRow("compression")]
    [DataRow("font")]
    [DataRow("font size")]
    public void Ssh_only_fields_do_not_apply_to_rdp(string field)
    {
        SavedSession session = field switch
        {
            "terminal" => Rdp() with { Terminal = TerminalTypes.Xterm },
            "forwards" => Rdp() with { Forwards = "D 1080" },
            "proxy" => Rdp() with { Proxy = "socks5://p:1080" },
            "x11" => Rdp() with { X11 = "localhost:0" },
            "agent forwarding" => Rdp() with { ForwardAgent = true },
            "environment" => Rdp() with { Environment = "A=b" },
            "key path" => Rdp() with { KeyPath = "~/.ssh/id" },
            "kerberos delegation" => Rdp() with { DelegateKerberos = true },
            "keepalive" => Rdp() with { KeepAlive = 5 },
            "compression" => Rdp() with { Compression = true },
            "font" => Rdp() with { Font = "Consolas" },
            _ => Rdp() with { FontSize = 12 },
        };

        Assert.IsFalse(SavedSession.TryValidate(session, out string error), field);
        StringAssert.StartsWith(error, field);
        StringAssert.Contains(error, "apply to an rdp session");
    }

    [TestMethod]
    [DataRow(@"C:\x\font.ttf")]
    [DataRow("file:///x")]
    [DataRow(@"\\server\font.ttf")]
    public void A_session_font_must_be_a_family_name(string font)
    {
        SavedSession session = new() { Name = "x", Host = "h.lan", User = "bmr", Font = font };

        Assert.IsFalse(SavedSession.TryValidate(session, out string error), font);
        StringAssert.Contains(error, "font must be a font family name");
    }

    [TestMethod]
    public void A_jump_host_must_be_an_ssh_session()
    {
        SavedSession rdpJump = Rdp() with { Name = "other" };
        SavedSession sshJump = rdpJump with { Name = "bastion", Protocol = SessionProtocol.Ssh, Auth = SavedSessionAuth.Key };

        Assert.IsFalse(SavedSession.TryValidate(Rdp() with { Jump = "other" }, [rdpJump], out string error));
        Assert.AreEqual("jump host must be an ssh session", error);

        SavedSession sshThroughRdp = sshJump with { Name = "web", Jump = "other" };
        Assert.IsFalse(SavedSession.TryValidate(sshThroughRdp, [rdpJump, sshThroughRdp], out error));
        Assert.AreEqual("jump host must be an ssh session", error);

        SavedSession throughSsh = Rdp() with { Jump = "bastion" };
        Assert.IsTrue(SavedSession.TryValidate(throughSsh, [sshJump, throughSsh], out _));
        Assert.IsTrue(SavedSession.TryValidate(throughSsh with { Protocol = SessionProtocol.Ssh }, [sshJump, throughSsh], out _));
    }

    [TestMethod]
    public void Rdp_credential_target_keeps_the_domain()
    {
        Assert.AreEqual(@"rdp:CORP\bmr@dc.lan:3389",
            SavedSession.RdpCredentialTargetOf(@"CORP\bmr", "dc.lan", 3389));
        Assert.AreEqual("rdp:bmr@dc.lan:3389",
            SavedSession.RdpCredentialTargetOf("  bmr ", "dc.lan", 3389));
        Assert.AreEqual("rdp:bmr@corp.lan@dc.lan:3390",
            SavedSession.RdpCredentialTargetOf("bmr@corp.lan", "dc.lan", 3390));
        SavedSession session = Rdp() with { User = @"CORP\bmr" };
        Assert.AreEqual(SavedSession.RdpCredentialTargetOf(@"CORP\bmr", "dc.lan", 3389), session.RdpCredentialTarget);

        Assert.IsTrue(SavedSession.TryValidate(Rdp() with { User = "bmr@corp.lan" }, out string rdpError), rdpError);
        Assert.IsFalse(SavedSession.TryValidate(Rdp() with { User = "bmr:x" }, out string colonError));
        Assert.AreEqual("user must be 0–256 characters without : or whitespace other than a space", colonError);
        SavedSession ssh = new() { Name = "w", Host = "win.lan", User = "bmr@corp.lan" };
        Assert.IsFalse(SavedSession.TryValidate(ssh, out string sshError));
        Assert.AreEqual("user must be 0–64 characters without whitespace, @ or :", sshError);
    }

    [TestMethod]
    public async Task Unknown_terminal_type_is_rejected_before_network()
    {
        string knownHosts = Path.Combine(Path.GetTempPath(), "ssh-validation-" + Guid.NewGuid().ToString("N"));
        var session = new Session();
        try
        {
            // The exact message, not only the type: another refusal would pass
            // a type-only check (vetting M-20).
            SshConnectException refusal = await Assert.ThrowsExactlyAsync<SshConnectException>(async () =>
                await session.ConnectAsync(
                    "user@127.0.0.1:1",
                    new AuthRequest { Kind = AuthKind.Password, Password = "unused" },
                    80,
                    24,
                    knownHosts,
                    _ => true,
                    terminal: "vt100"));
            Assert.AreEqual("terminal type must be xterm-256color, xterm-direct or xterm", refusal.Message);
        }
        finally
        {
            await session.DisposeAsync();
            if (File.Exists(knownHosts))
            {
                File.Delete(knownHosts);
            }
        }
    }

    [TestMethod]
    public void A_key_under_tilde_ssh_resolves_in_the_key_folder()
    {
        // The editor lists keys in the key folder as ~/.ssh/name; connecting
        // must read that same file, so tests with SSH_KEY_DIR never reach the
        // user's real ~/.ssh.
        string folder = Path.Combine(Path.GetTempPath(), "ssh-keydir-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("SSH_KEY_DIR");
        try
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", folder);
            Assert.AreEqual(Path.Combine(folder, "id_ed25519"), Session.ResolveKeyPath("~/.ssh/id_ed25519"));
            Assert.AreEqual(Path.Combine(folder, "id_ed25519"), Session.ResolveKeyPath(@"~\.ssh\id_ed25519"));
            Assert.AreEqual("~/.ssh/id_ed25519", Session.DisplayKey(Path.Combine(folder, "id_ed25519")));
            Assert.AreEqual(@"C:\keys\k", Session.ResolveKeyPath(@"C:\keys\k"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_KEY_DIR", previous);
        }
    }
}
