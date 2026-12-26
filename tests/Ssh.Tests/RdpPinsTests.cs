using System.IO;
using Ssh.App;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public sealed class RdpPinsTests
{
    [TestMethod]
    public void A_pin_is_per_target_and_jump_and_other_lines_stay()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-rdp-pins-" + Guid.NewGuid().ToString("N"));
        string locked = Path.Combine(Path.GetTempPath(), "ssh-rdp-pins-locked-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "# kept\n[pc]:3389 via [hop]:22 SHA256:old key-SHA256:k0\n[pc]:3389 via [hop2]:22 SHA256:two key-SHA256:k2\n");
        try
        {
            var pins = new RdpPins(path);
            Assert.AreEqual(new RdpServerCertificate("SHA256:old", "key-SHA256:k0"), pins.Find("pc", 3389, "hop", 22), "the pin through hop");
            Assert.AreEqual(new RdpServerCertificate("SHA256:two", "key-SHA256:k2"), pins.Find("pc", 3389, "hop2", 22), "the same name through another jump host is another pin");
            Assert.IsNull(pins.Find("pc", 3390, "hop", 22), "another port has none");

            pins.Save("pc", 3389, "hop", 22, new RdpServerCertificate("SHA256:new", "key-SHA256:k1"));
            Assert.AreEqual(
                "# kept\n[pc]:3389 via [hop]:22 SHA256:new key-SHA256:k1\n[pc]:3389 via [hop2]:22 SHA256:two key-SHA256:k2\n",
                File.ReadAllText(path),
                "only that line changed, in its place");
            pins.Save("other", 3389, "hop", 22, new RdpServerCertificate("SHA256:o", "key-SHA256:ko"));
            StringAssert.EndsWith(File.ReadAllText(path), "[pc]:3389 via [hop2]:22 SHA256:two key-SHA256:k2\n[other]:3389 via [hop]:22 SHA256:o key-SHA256:ko\n", "a new pin is appended");

            // A pins file that exists but cannot be read is not a first connection (D4).
            File.WriteAllText(locked, "[pc]:3389 via [hop]:22 SHA256:old key-SHA256:k0\n");
            using (var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var unreadable = new RdpPins(locked);
                Assert.ThrowsExactly<IOException>(() => unreadable.Find("pc", 3389, "hop", 22), "an unreadable pins file is an error, never no pin");
            }

            Assert.IsNull(new RdpPins(Path.Combine(Path.GetTempPath(), "ssh-rdp-pins-none-" + Guid.NewGuid().ToString("N"))).Find("pc", 3389, "hop", 22), "no file is no pin");
            Assert.IsNull(new RdpPins(Path.Combine(Path.GetTempPath(), "ssh-rdp-pins-dir-" + Guid.NewGuid().ToString("N"), "rdp_known_hosts")).Find("pc", 3389, "hop", 22), "no folder is no pin");
        }
        finally
        {
            File.Delete(path);
            File.Delete(locked);
        }
    }
}
