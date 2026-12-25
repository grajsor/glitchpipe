using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SavedPasswordsTests
{
    [TestMethod]
    public void A_failed_undo_forgets_the_deleted_sessions_password()
    {
        int forgot = 0;
        Assert.IsNull(SessionDrawer.RestoreOrForget(() => { }, () => forgot++));
        Assert.AreEqual(0, forgot, "a restore that worked keeps the password");
        Assert.AreEqual<(string, string)?>(("saved sessions changed · nothing to undo", "Warn"),
            SessionDrawer.RestoreOrForget(() => throw new InvalidOperationException("changed"), () => forgot++));
        Assert.AreEqual(1, forgot);
        Assert.AreEqual<(string, string)?>(("saved sessions could not be written · disk full", "Bad"),
            SessionDrawer.RestoreOrForget(() => throw new IOException("disk full"), () => forgot++));
        Assert.AreEqual(2, forgot, "a write failure leaves the session deleted, so its password goes too");
        Assert.AreEqual<(string, string)?>(("saved sessions could not be written · denied", "Bad"),
            SessionDrawer.RestoreOrForget(() => throw new UnauthorizedAccessException("denied"), () => forgot++));
        Assert.AreEqual(3, forgot);
    }

    [TestMethod]
    public void A_password_round_trips_through_credential_manager_and_is_forgotten()
    {
        // A unique prefix, deleted below: the user's own ssh: credentials are
        // never read or written.
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        const string target = "bmr@nas.lan:2222";
        try
        {
            Assert.IsNull(SavedPasswords.Read(target));
            SavedPasswords.Write(target, "pa55 wörd");
            Assert.AreEqual("pa55 wörd", SavedPasswords.Read(target));

            var stillUsed = new SavedSession { Name = "nas", Host = "nas.lan", Port = 2222, User = "bmr", Auth = SavedSessionAuth.Password };
            SavedPasswords.ForgetUnused(target, [stillUsed]);
            Assert.IsTrue(SavedPasswords.Exists(target), "another password session still uses it");

            SavedPasswords.ForgetUnused(target, [stillUsed with { Auth = SavedSessionAuth.Key }]);
            Assert.IsFalse(SavedPasswords.Exists(target));
            SavedPasswords.Delete(target); // deleting twice is fine
        }
        finally
        {
            SavedPasswords.Delete(target);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }

    [TestMethod]
    public void A_password_jump_without_a_saved_password_is_usable()
    {
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        var password = new SavedSession { Name = "hop", Host = "hop.lan", User = "bmr", Auth = SavedSessionAuth.Password };
        try
        {
            Assert.IsNull(SavedPasswords.Read(password.Target));
            Assert.IsTrue(password.TryAsJump(out JumpHost? jump, out string error), error);
            Assert.AreEqual(AuthKind.Password, jump!.Auth.Kind);
            Assert.IsNull(jump.Auth.SavedPassword!(), "the tab asks for it");

            SavedPasswords.Write(password.Target, "hop secret");
            Assert.IsTrue(password.TryAsJump(out jump, out _));
            Assert.AreEqual("hop secret", jump!.Auth.SavedPassword!(), "a saved one is used without asking");
        }
        finally
        {
            SavedPasswords.Delete(password.Target);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }

    [TestMethod]
    public void A_jump_host_is_a_session_that_connects_without_asking()
    {
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        var key = new SavedSession { Name = "hop", Host = "hop.lan", User = "bmr", Auth = SavedSessionAuth.Key, KeyPath = "~/.ssh/id_ed25519" };
        SavedSession password = key with { Auth = SavedSessionAuth.Password, KeyPath = "" };
        try
        {
            Assert.IsTrue(key.TryAsJump(out JumpHost? jump, out _));
            Assert.AreEqual(new JumpHost("hop", "bmr@hop.lan", jump!.Auth), jump);
            Assert.AreEqual("~/.ssh/id_ed25519", jump.Auth.KeyPath);

            Assert.IsTrue(password.TryAsJump(out jump, out string error));
            Assert.IsNull(jump!.Auth.SavedPassword!(), "the tab asks for it");
            SavedPasswords.Write(password.Target, "hop secret");
            Assert.IsTrue(password.TryAsJump(out jump, out _));
            Assert.AreEqual("hop secret", jump!.Auth.SavedPassword!());

            Assert.IsFalse((key with { User = "", AskUser = true }).TryAsJump(out _, out error));
            StringAssert.StartsWith(error, "jump host hop has no user");
            Assert.IsTrue((key with { User = "" }).TryAsJump(out jump, out _), "the Windows user name");
            Assert.AreEqual($"{Environment.UserName}@hop.lan", jump!.Target);

            Assert.IsFalse(SavedSession.TryValidate(key with { Jump = "HOP" }, out error), "not itself");
            Assert.AreEqual("jump host must be another saved session", error);
        }
        finally
        {
            SavedPasswords.Delete(password.Target);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }

    [TestMethod]
    public void A_proxy_password_stays_while_a_session_uses_that_proxy()
    {
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        var one = new SavedSession { Name = "one", Host = "a.lan", User = "bmr", Proxy = "http://px@proxy.lan:3128" };
        SavedSession two = one with { Name = "two", Host = "b.lan" };
        const string target = "proxy:px@proxy.lan:3128";
        try
        {
            Assert.AreEqual(target, one.ParsedProxy!.CredentialTarget);
            SavedPasswords.Write(target, "proxy secret");

            SavedPasswords.ForgetUnusedProxy(one, [two]);
            Assert.AreEqual("proxy secret", SavedPasswords.Read(target), "two still goes through that proxy");

            SavedPasswords.Follow(two, two with { Proxy = "" }, [two with { Proxy = "" }]);
            Assert.IsNull(SavedPasswords.Read(target), "no session uses the proxy: forgotten");

            SavedPasswords.ForgetUnusedProxy(one with { Proxy = "socks5://proxy.lan:1080" }, []); // no user: nothing to forget
        }
        finally
        {
            SavedPasswords.Delete(target);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }

    [TestMethod]
    public void A_saved_password_follows_a_changed_target_and_goes_with_key_auth()
    {
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        var original = new SavedSession { Name = "nas", Host = "nas.lan", Port = 22, User = "bmr", Auth = SavedSessionAuth.Password };
        SavedSession moved = original with { Port = 2222 };
        SavedSession[] jumps = [new() { Name = "a", Host = "a.lan" }, new() { Name = "b", Host = "b.lan" }];
        var desk = new SavedSession { Name = "desk", Host = "10.0.0.5", Port = 3389, User = "bmr", Protocol = SessionProtocol.Rdp, Jump = "a" };
        string behindA = SavedPasswords.CredentialTargetOf(desk, jumps);
        try
        {
            SavedPasswords.Write(original.Target, "secret");
            SavedPasswords.Follow(original, moved, [moved]);
            Assert.AreEqual("secret", SavedPasswords.Read(moved.Target), "the password moves with the target");
            Assert.IsNull(SavedPasswords.Read(original.Target), "and the old target is forgotten");

            // Never another user's or another computer's.
            Assert.AreEqual("secret", SavedPasswords.ReadForLogin("bmr", moved.Host, moved.Port), "its own user's login");
            Assert.IsNull(SavedPasswords.ReadForLogin("BMR", moved.Host, moved.Port), "a user whose name differs only in capitals");
            SavedPasswords.Write(behindA, "desk's");
            Assert.AreEqual("desk's", SavedPasswords.Read(behindA));
            Assert.IsNull(SavedPasswords.Read(SavedPasswords.CredentialTargetOf(desk with { Jump = "b" }, jumps)), "the same address behind another jump host");

            SavedPasswords.Follow(moved, moved with { Auth = SavedSessionAuth.Key }, [moved with { Auth = SavedSessionAuth.Key }]);
            Assert.IsNull(SavedPasswords.Read(moved.Target), "key auth forgets it");
        }
        finally
        {
            SavedPasswords.Delete(original.Target);
            SavedPasswords.Delete(moved.Target);
            SavedPasswords.Delete(behindA);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }
}
