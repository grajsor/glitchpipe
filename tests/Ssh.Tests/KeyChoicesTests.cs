using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class KeyChoicesTests
{
    [TestMethod]
    public void The_list_has_every_key_in_use_once()
    {
        string sshKey = Path.Combine(Session.KeyDirectory, "id_ed25519");
        IReadOnlyList<string> list = KeyChoices.Build(
            ["~/.ssh/id_ed25519", "~/.ssh/id_rsa"],
            [
                new SavedSession { Name = "a", KeyPath = sshKey },
                new SavedSession { Name = "b", KeyPath = @"D:\keys\cluster" },
                new SavedSession { Name = "c", KeyPath = @"d:\KEYS\Cluster" },
            ],
            [@"C:\a\other"]);
        string[] expected = ["default", "~/.ssh/id_ed25519", "~/.ssh/id_rsa", @"C:\a\other", @"D:\keys\cluster"];
        CollectionAssert.AreEqual(expected, list.ToArray());
    }
}
