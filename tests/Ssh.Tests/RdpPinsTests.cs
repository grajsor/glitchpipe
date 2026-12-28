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

    /// <summary>
    /// What stands between a computer behind a jump host and its password: only a server that matches its pin, or that the
    /// user said yes to, is verified, and one that offers less than its pin remembers is asked about.
    /// </summary>
    [TestMethod]
    public async Task Only_the_pinned_server_or_a_yes_is_verified()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-rdp-pin-check-" + Guid.NewGuid().ToString("N"));
        var pins = new RdpPins(path);
        var known = new RdpServerCertificate("SHA256:a", "key-SHA256:a", CredSsp: true);
        var weaker = known with { CredSsp = false };
        var renewed = new RdpServerCertificate("SHA256:b", "key-SHA256:a", CredSsp: true);
        var stranger = new RdpServerCertificate("SHA256:c", "key-SHA256:c", CredSsp: true);
        var asked = new List<string>();

        // The user's answers in turn; a question nobody expects fails the check.
        async Task<RdpPinAnswer> CheckAsync(RdpProbeAnswer probe, RdpServerCertificate? shown, CancellationToken cancel = default, params Func<bool>[] answers)
        {
            asked.Clear();
            RdpPinResult result = await RdpPinCheck.RunAsync(
                new RdpProbeResult(probe, shown?.CredSsp ?? false, shown),
                new SavedSession { Name = "pc", Host = "pc", Port = 3389 },
                new JumpHost("hop", "user@hop", new AuthRequest()),
                pins,
                (question, _) =>
                {
                    asked.Add(question);
                    return Task.FromResult(answers[asked.Count - 1]());
                },
                () => true,
                cancel);
            Assert.HasCount(answers.Length, asked, string.Join(" | ", asked));
            Assert.AreEqual(result.Answer == RdpPinAnswer.Ended, result.Reason.Length > 0, "an end has its reason, and only an end");
            return result.Answer;
        }

        RdpServerCertificate? Pin() => pins.Find("pc", 3389, "hop", 22);
        static bool Yes() => true;
        static bool No() => false;
        try
        {
            // No certificate and no pin: it may go on, but never as verified.
            Assert.AreEqual(RdpPinAnswer.NotVerified, await CheckAsync(RdpProbeAnswer.NoTls, null), "nobody verified this one");

            Assert.AreEqual(RdpPinAnswer.Ended, await CheckAsync(RdpProbeAnswer.Certificate, known, default, No), "a first connection declined");
            Assert.IsNull(Pin(), "a no pins nothing");
            Assert.AreEqual(RdpPinAnswer.Pinned, await CheckAsync(RdpProbeAnswer.Certificate, known, default, Yes), "a first connection trusted");
            Assert.AreEqual(known, Pin());
            Assert.AreEqual(RdpPinAnswer.Pinned, await CheckAsync(RdpProbeAnswer.Certificate, known), "the pinned server is not asked about");

            // Pinned, and no certificate to be seen: refused, whatever the reason.
            foreach (RdpProbeAnswer probe in Enum.GetValues<RdpProbeAnswer>())
            {
                Assert.AreEqual(RdpPinAnswer.Ended, await CheckAsync(probe, null), $"a pinned server without a certificate: {probe}");
            }

            // The same certificate with less protection: only with a yes.
            Assert.AreEqual(RdpPinAnswer.Ended, await CheckAsync(RdpProbeAnswer.Certificate, weaker, default, No), "less protection declined");
            StringAssert.Contains(asked[0], "no protected login");
            Assert.AreEqual(known, Pin(), "the pin still remembers it");
            Assert.AreEqual(RdpPinAnswer.Pinned, await CheckAsync(RdpProbeAnswer.Certificate, weaker, default, Yes), "less protection taken");
            Assert.AreEqual(weaker, Pin());
            pins.Save("pc", 3389, "hop", 22, known);

            Assert.AreEqual(RdpPinAnswer.Ended, await CheckAsync(RdpProbeAnswer.Certificate, stranger, default, No), "another server declined");
            Assert.AreEqual(known, Pin(), "a no replaces nothing");
            Assert.AreEqual(RdpPinAnswer.Pinned, await CheckAsync(RdpProbeAnswer.Certificate, stranger, default, Yes), "another server taken");
            Assert.AreEqual(stranger, Pin());
            pins.Save("pc", 3389, "hop", 22, known);

            // Cancelled while the question is up: a yes that comes with it counts for nothing.
            using (var cancel = new CancellationTokenSource())
            {
                bool CancelThenYes()
                {
                    cancel.Cancel();
                    return true;
                }

                Assert.AreEqual(RdpPinAnswer.Stopped, await CheckAsync(RdpProbeAnswer.Certificate, stranger, cancel.Token, CancelThenYes), "cancelled");
                Assert.AreEqual(known, Pin(), "a cancelled connect replaces nothing");
            }

            // Another tab pins another server while the question is up: the yes was to the old pin, so it is asked again.
            var other = new RdpServerCertificate("SHA256:d", "key-SHA256:d", CredSsp: true);
            bool PinnedElsewhere()
            {
                pins.Save("pc", 3389, "hop", 22, other);
                return true;
            }

            Assert.AreEqual(RdpPinAnswer.Ended, await CheckAsync(RdpProbeAnswer.Certificate, stranger, default, PinnedElsewhere, No), "asked again");
            Assert.AreEqual(other, Pin());

            // The pinned key in a new certificate is the same server: no question, and the pin follows it.
            pins.Save("pc", 3389, "hop", 22, known);
            Assert.AreEqual(RdpPinAnswer.Pinned, await CheckAsync(RdpProbeAnswer.Certificate, renewed), "renewed");
            Assert.AreEqual(renewed, Pin());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
