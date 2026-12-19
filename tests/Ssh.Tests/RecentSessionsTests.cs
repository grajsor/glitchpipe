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
        for (int number = 1; number <= 21; number++)
        {
            recent.Connected($"s{number}");
        }

        Assert.AreEqual(20, recent.Names.Count, "20 names");
        Assert.AreEqual("s21", recent.Names[0], "s21 is first");
        Assert.AreEqual("s2", recent.Names[19], "s2 is last");
        recent.Connected("s3");
        Assert.AreEqual("s3", recent.Names[0], "s3 moves to the front, still 20");
        Assert.AreEqual(20, recent.Names.Count, "still 20 names");
        recent.Connected("S3");
        Assert.AreEqual("S3", recent.Names[0], "the newest spelling wins, still 20");
        Assert.AreEqual(20, recent.Names.Count, "still 20 names after respelling");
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
