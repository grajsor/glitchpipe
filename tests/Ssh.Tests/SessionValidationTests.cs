using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SessionValidationTests
{
    [TestMethod]
    public async Task Unknown_terminal_type_is_rejected_before_network()
    {
        string knownHosts = Path.Combine(Path.GetTempPath(), "ssh-validation-" + Guid.NewGuid().ToString("N"));
        var session = new Session();
        try
        {
            await Assert.ThrowsExactlyAsync<SshConnectException>(async () =>
                await session.ConnectAsync(
                    "user@127.0.0.1:1",
                    new AuthRequest { Kind = AuthKind.Password, Password = "unused" },
                    80,
                    24,
                    knownHosts,
                    _ => true,
                    terminal: "vt100"));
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
