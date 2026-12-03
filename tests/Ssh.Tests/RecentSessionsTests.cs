using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class RecentSessionsTests
{
    private static readonly SavedSession[] AAndB = [Saved("a"), Saved("b")];

    private string _directory = string.Empty;
    private string _path = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-recent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "recent-sessions.json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temp directory is the OS's to clean.
        }
    }

    [TestMethod]
    public void Connected_moves_to_the_front_dedupes_and_caps()
    {
        var recent = new RecentSessions(_path);
        foreach (string name in new[] { "a", "b", "c", "d", "e", "f" })
        {
            recent.Connected(name);
        }

        Assert.AreEqual("f,e,d,c,b", Names(recent));
        recent.Connected("c");
        Assert.AreEqual("c,f,e,d,b", Names(recent), "c moves to the front, still five");
        recent.Connected("C");
        Assert.AreEqual("C,f,e,d,b", Names(recent), "the newest spelling wins");
    }

    [TestMethod]
    public void A_removed_name_stays_out_until_connected_again()
    {
        var recent = new RecentSessions(_path);
        recent.Connected("a");
        recent.Connected("b");
        recent.Removed(["b"]);
        Assert.AreEqual("a", Visible(recent), "b is hidden");
        recent.Connected("b");
        Assert.AreEqual("b,a", Visible(recent), "connecting b brings it back");
        Assert.AreEqual(0, recent.RemovedNames.Count);
    }

    [TestMethod]
    public void Visible_drops_a_renamed_or_deleted_session()
    {
        var recent = new RecentSessions(_path);
        recent.Connected("old");
        Assert.AreEqual(0, recent.Visible([Saved("new")]).Count);
        Assert.AreEqual("old", Names(recent), "the name stays until the list is rebuilt");
    }

    [TestMethod]
    public void The_file_round_trips()
    {
        var recent = new RecentSessions(_path);
        recent.Connected("a");
        recent.Connected("b");
        recent.Removed(["a"]);

        var read = new RecentSessions(_path);
        Assert.AreEqual("b,a", Names(read));
        Assert.AreEqual("a", string.Join(',', read.RemovedNames));
    }

    private static SavedSession Saved(string name) => new() { Name = name, Host = "h", User = "u" };

    private static string Names(RecentSessions recent) => string.Join(',', recent.Names);

    private static string Visible(RecentSessions recent) => string.Join(',', recent.Visible(AAndB).Select(session => session.Name));
}
