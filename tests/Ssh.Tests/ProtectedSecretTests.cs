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
        const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        Assert.IsNull(typeof(SessionView).GetField("_rdpLoginPassword", Instance), "the dialog's password is an argument of the connect, not a field");
        Type pending = typeof(SessionView).GetNestedType("RdpPendingSave", BindingFlags.NonPublic)!;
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
