using System.IO;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>Synchronising two folders (PLAN.md 7.1): it can replace and delete, so it does neither when in doubt.</summary>
[TestClass]
public sealed class FolderSyncTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-local-files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>
    /// The right side is made exactly like the left, the way that replaces and deletes the
    /// most. Nothing here gets as far as the Recycle Bin unless the test fails.
    /// </summary>
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Synchronise_leaves_what_changed_and_deletes_nothing_after_a_failed_copy()
    {
        // Replaced since the list was made, or come where it had nothing.
        Put(@"copy\left\a.txt", "mine", hour: 2);
        Put(@"copy\left\new.txt", "mine");
        Put(@"copy\left\folder\in.txt", "mine");
        Put(@"copy\left\fine.txt", "mine");
        Put(@"copy\right\a.txt", "theirs");
        SyncList list = await ReadAsync("copy");
        Assert.AreEqual(new SyncCounts(4, 0, 0, 0, 0), list.Count(), "all four are to be copied");
        Put(@"copy\right\a.txt", "changed", hour: 1);
        Put(@"copy\right\new.txt", "came");
        Put(@"copy\right\folder\in.txt", "came");
        CopyReport report = await RunAsync(list);
        Assert.AreEqual("a.txt=changed folder/in.txt=came new.txt=came fine.txt=mine", Files(@"copy\right", "a.txt", @"folder\in.txt", "new.txt", "fine.txt"));
        Assert.AreEqual("a.txt, folder, new.txt", ChangedMeanwhile(report));

        // To be deleted, and changed since: a file, and something new deep in a folder.
        Directory.CreateDirectory(Path.Combine(_directory, @"delete\left"));
        Put(@"delete\right\file.txt", "old");
        Put(@"delete\right\folder\deep\old.txt", "old");
        list = await ReadAsync("delete");
        Assert.AreEqual(new SyncCounts(0, 0, 0, 2, 0), list.Count(), "both files are to be deleted");
        Put(@"delete\right\file.txt", "changed");
        Put(@"delete\right\folder\deep\new.txt", "came");
        Assert.IsFalse(list.Items().Any(item => CopyQueue.Recyclable(item, Path.Combine(item.FromFolder, item.Entry.Name))), "neither goes along with another file's delete");
        report = await RunAsync(list);
        Assert.AreEqual("file.txt=changed folder/deep/old.txt=old folder/deep/new.txt=came", Files(@"delete\right", "file.txt", @"folder\deep\old.txt", @"folder\deep\new.txt"));
        Assert.AreEqual("file.txt, folder", ChangedMeanwhile(report));

        // Nothing changed, but one of the files cannot be read: the copies come first, and the delete does not come.
        Put(@"failed\left\locked.txt", "mine");
        Put(@"failed\left\open.txt", "mine");
        Put(@"failed\right\extra.txt", "theirs");
        list = await ReadAsync("failed");
        Assert.AreEqual(new SyncCounts(2, 0, 0, 1, 0), list.Count(), "two to copy and one to delete");
        using (new FileStream(Path.Combine(_directory, @"failed\left\locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            report = await RunAsync(list);
        }

        Assert.AreEqual("extra.txt=theirs open.txt=mine", Files(@"failed\right", "extra.txt", "open.txt"));
        Assert.AreEqual("locked.txt", string.Join(", ", report.Failed.Select(problem => problem.Name)));
        Assert.IsTrue(report.NothingDeleted, "it says that nothing was deleted");
    }

    private async Task<SyncList> ReadAsync(string pair)
    {
        var left = new SyncSide(Local: true, Path.Combine(_directory, pair, "left"), "the left side");
        var right = new SyncSide(Local: true, Path.Combine(_directory, pair, "right"), "the right side");
        SyncList list = await FolderSync.ReadAsync(left, right, inside: true, server: null!, new Progress<int>(), CancellationToken.None);
        list.Follow(SyncWay.RightLikeLeft);
        return list;
    }

    private static async Task<CopyReport> RunAsync(SyncList list) => await new CopyQueue(new LocalFiles(), null!).Add(list.Items());

    private static string ChangedMeanwhile(CopyReport report) =>
        string.Join(", ", report.Failed.Where(problem => problem.Reason == "changed meanwhile").Select(problem => problem.Name).Order(StringComparer.Ordinal));

    private void Put(string path, string text, int hour = 0)
    {
        string full = Path.Combine(_directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        File.SetLastWriteTimeUtc(full, new DateTime(2026, 12, 1, 10 + hour, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>What these files hold now, <c>gone</c> for one that is not there.</summary>
    private string Files(string folder, params string[] names) => string.Join(' ', names.Select(name =>
    {
        string path = Path.Combine(_directory, folder, name);
        return $"{name.Replace('\\', '/')}={(File.Exists(path) ? File.ReadAllText(path) : "gone")}";
    }));
}
