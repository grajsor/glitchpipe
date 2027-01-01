using System.Reflection;
using System.Text;
using Ssh.App;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class ProtectedSecretTests
{
    [TestMethod]
    public void An_rdp_tab_keeps_its_typed_password_only_encrypted()
    {
        Type? pending = typeof(SessionView).GetNestedType("RdpPendingSave", BindingFlags.NonPublic);
        Assert.IsNotNull(pending, "RdpPendingSave has another name");
        Assert.AreEqual(typeof(ProtectedSecret), pending.GetProperty("Password")!.PropertyType, "a password waiting for the logon is encrypted in memory");
    }

    [TestMethod]
    public void Keeps_no_plain_text_and_reveals_it_once_asked()
    {
        byte[] plain = Encoding.UTF8.GetBytes("correct horse");
        ProtectedSecret secret = new("correct horse");
        byte[] buffer = secret.Buffer;
        try
        {
            Assert.IsFalse(Contains(buffer, plain), "the buffer holds no plain text");
            Assert.AreEqual("correct horse", secret.Reveal(), "the secret comes back");
        }
        finally
        {
            secret.Dispose();
        }

        Assert.IsTrue(buffer.All(value => value == 0), "Dispose zeroes the buffer");
        Assert.ThrowsExactly<ObjectDisposedException>(() => secret.Reveal());
    }

    [TestMethod]
    public void A_duplicates_secrets_go_only_to_the_logins_they_were_typed_for()
    {
        using LoginReuse reuse = new(
            "me@a:22",
            new ProtectedSecret("passphrase"),
            new ProtectedSecret("password"),
            "me@j:22",
            new ProtectedSecret("jump-passphrase"),
            new ProtectedSecret("jump-password"));

        // The target's own address, whatever the case.
        AuthRequest password = new() { Kind = AuthKind.Password };
        JumpHost passwordJump = new("j", "me@j:22", new AuthRequest { Kind = AuthKind.Password });
        Assert.IsTrue(reuse.GiveTo("me@A:22", password, passwordJump), "a password login at the same address gets its password");
        Assert.AreEqual("password", password.Password, "the password is given");
        Assert.IsNull(password.Passphrase, "a password login gets no passphrase");

        // Another address gets nothing.
        AuthRequest otherHost = new() { Kind = AuthKind.Password };
        JumpHost otherHostJump = new("j", "me@j:22", new AuthRequest { Kind = AuthKind.Password });
        Assert.IsFalse(reuse.GiveTo("me@b:22", otherHost, otherHostJump), "another address gets no password");
        Assert.IsNull(otherHost.Password, "the password stays empty");
        Assert.IsNull(otherHost.Passphrase, "the passphrase stays empty");

        // A password typed since wins.
        AuthRequest typed = new() { Kind = AuthKind.Password, Password = "typed" };
        JumpHost typedJump = new("j", "me@j:22", new AuthRequest { Kind = AuthKind.Password });
        Assert.IsFalse(reuse.GiveTo("me@a:22", typed, typedJump), "a login with its own password is given none");
        Assert.AreEqual("typed", typed.Password, "the typed password stays");

        // Kerberos takes neither a password nor a passphrase; the jump host still gets its own.
        AuthRequest kerberos = new() { Kind = AuthKind.Kerberos };
        JumpHost kerberosJump = new("j", "me@j:22", new AuthRequest { Kind = AuthKind.Password });
        Assert.IsFalse(reuse.GiveTo("me@a:22", kerberos, kerberosJump), "Kerberos is given nothing");
        Assert.IsNull(kerberos.Password, "a Kerberos login gets no password");
        Assert.IsNull(kerberos.Passphrase, "a Kerberos login gets no passphrase");
        Assert.AreEqual("jump-password", kerberosJump.Auth.Password, "the password jump host still gets its password");

        // A key login gets its passphrase and its password; a password jump host gets its password.
        AuthRequest key = new() { Kind = AuthKind.Key };
        JumpHost keyPasswordJump = new("j", "me@j:22", new AuthRequest { Kind = AuthKind.Password });
        Assert.IsTrue(reuse.GiveTo("me@a:22", key, keyPasswordJump), "a key login at the same address gets its password");
        Assert.AreEqual("passphrase", key.Passphrase, "the key login gets its passphrase");
        Assert.AreEqual("password", key.Password, "the key login gets its password");
        Assert.AreEqual("jump-password", keyPasswordJump.Auth.Password, "the password jump host gets its password");
        Assert.IsNull(keyPasswordJump.Auth.Passphrase, "a password jump host gets no passphrase");

        // The same with a key login at the jump host: it gets its passphrase.
        AuthRequest key2 = new() { Kind = AuthKind.Key };
        JumpHost keyJump = new("j", "me@j:22", new AuthRequest { Kind = AuthKind.Key });
        Assert.IsTrue(reuse.GiveTo("me@a:22", key2, keyJump), "the target's key login still gets its password");
        Assert.AreEqual("passphrase", key2.Passphrase, "the target gets its passphrase");
        Assert.AreEqual("password", key2.Password, "the target gets its password");
        Assert.AreEqual("jump-passphrase", keyJump.Auth.Passphrase, "the key jump host gets its passphrase");
        Assert.IsNull(keyJump.Auth.Password, "a key jump host gets no password");

        // A jump host at another address gets nothing, whatever the target.
        AuthRequest targetKey = new() { Kind = AuthKind.Key };
        JumpHost otherKeyJump = new("j", "me@other:22", new AuthRequest { Kind = AuthKind.Key });
        Assert.IsTrue(reuse.GiveTo("me@a:22", targetKey, otherKeyJump), "the target's secrets are still given");
        Assert.AreEqual("passphrase", targetKey.Passphrase, "the target gets its passphrase");
        Assert.IsNull(otherKeyJump.Auth.Passphrase, "a jump host at another address gets no passphrase");
        AuthRequest targetPassword = new() { Kind = AuthKind.Password };
        JumpHost otherPasswordJump = new("j", "me@other:22", new AuthRequest { Kind = AuthKind.Password });
        Assert.IsTrue(reuse.GiveTo("me@a:22", targetPassword, otherPasswordJump), "the target's password is still given");
        Assert.AreEqual("password", targetPassword.Password, "the target gets its password");
        Assert.IsNull(otherPasswordJump.Auth.Password, "a jump host at another address gets no password");
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (int start = 0; start + needle.Length <= haystack.Length; start++)
        {
            int i = 0;
            while (i < needle.Length && haystack[start + i] == needle[i])
            {
                i++;
            }

            if (i == needle.Length)
            {
                return true;
            }
        }

        return false;
    }
}
