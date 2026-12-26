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

        // What skip names is neither copied nor replaced, and no folder with some of it is deleted. A newer file that is to go
        // for an older one is asked about, though nothing is deleted.
        Put(@"skip\left\only\in.txt", "mine");
        Put(@"skip\left\only\in.log", "mine");
        Put(@"skip\left\only\.git\config", "mine");
        Put(@"skip\left\both.log", "mine", hour: 2);
        Put(@"skip\left\newer.txt", "mine");
        Put(@"skip\right\both.log", "theirs");
        Put(@"skip\right\newer.txt", "theirs", hour: 1);
        Put(@"skip\right\.git\config", "theirs");
        Put(@"skip\right\old\deep\old.log", "theirs");
        Put(@"skip\right\old\old.txt", "theirs");
        Assert.IsTrue(FileFilter.TryParse(string.Empty, ".git/; *.log", out FileFilter skip, out _));
        list = await ReadAsync("skip", skip);
        Assert.AreEqual(new SyncCounts(2, 0, 0, 0, 0) { OlderToRight = 1 }, list.Count(), "only the two .txt go");
        Assert.IsTrue(list.Count().LosesFiles, "it asks first");
        list.Follow(SyncWay.ToRight);
        Assert.IsFalse(list.Count().LosesFiles, "the newer one stays, so there is nothing to ask");
        report = await RunAsync(list);
        Assert.AreEqual("only/in.txt=mine only/in.log=gone only/.git/config=gone", Files(@"skip\right", @"only\in.txt", @"only\in.log", @"only\.git\config"));
        Assert.AreEqual(
            "both.log=theirs newer.txt=theirs .git/config=theirs old/deep/old.log=theirs old/old.txt=theirs",
            Files(@"skip\right", "both.log", "newer.txt", @".git\config", @"old\deep\old.log", @"old\old.txt"));

        // What it picks: never the older of two files, and never a folder it could not see all of, or with a link in it.
        list = await FolderSync.ReadAsync(
            new SyncSide(Local: true, "left", "the left side"),
            new SyncSide(Local: false, "right", "the right side"),
            inside: true,
            (_, folder) => folder switch
            {
                "left" => Listed(("newer", FileKind.File, 1), ("older", FileKind.File, 0), ("alone", FileKind.File, 0)),
                "right" => Listed(("newer", FileKind.File, 0), ("older", FileKind.File, 1), ("extra", FileKind.File, 0), ("linked", FileKind.Folder, 0), ("shut", FileKind.Folder, 0)),
                "right/linked" => Listed(("file", FileKind.File, 0), ("link", FileKind.Link, 0)),
                _ => Task.FromException<IReadOnlyList<FileEntry>>(new IOException("no")),
            },
            new Progress<int>(),
            CancellationToken.None);
        Assert.AreEqual("alone newer older", Chosen(list, SyncWay.RightLikeLeft, FileWork.Copy));
        Assert.AreEqual("extra", Chosen(list, SyncWay.RightLikeLeft, FileWork.Delete));
        Assert.AreEqual("alone newer", Chosen(list, SyncWay.ToRight, FileWork.Copy));
        Assert.AreEqual(string.Empty, Chosen(list, SyncWay.ToRight, FileWork.Delete));

        // A program still has the file open: Windows' list of the folder has the size from before.
        Put(@"open\left\live.log", "line");
        Put(@"open\right\live.log", "line");
        using (var open = new FileStream(Path.Combine(_directory, @"open\left\live.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0))
        {
            open.Write("another line"u8);
            list = await ReadAsync("open");
        }

        Assert.AreEqual((1, 0), (list.Lines.Count, list.Same), "what was written since is seen");

        // A cut copy left half of the server's file, which is newer than the whole one here: no way takes it, nor a
        // folder with one in it. One that is alike is alike.
        var copies = new ContinuedUploads();
        copies.MarkHalf("right/half");
        copies.MarkHalf("right/alike");
        copies.MarkHalf("right/only/deep/half");
        list = await FolderSync.ReadAsync(
            new SyncSide(Local: true, "left", "the left side"),
            new SyncSide(Local: false, "right", "the right side"),
            inside: true,
            (onLeft, folder) => folder switch
            {
                "right/only" => Listed(("deep", FileKind.Folder, 0)),
                "right/only/deep" => Listed(("half", FileKind.File, 0)),
                "right" => Listed(("half", FileKind.File, 1), ("alike", FileKind.File, 0), ("only", FileKind.Folder, 0)),
                _ => Listed(("half", FileKind.File, 0), ("alike", FileKind.File, 0)),
            },
            new Progress<int>(),
            CancellationToken.None,
            copies);
        Assert.AreEqual((2, 1), (list.Lines.Count, list.Same), "only the half one and the folder are shown");
        foreach (SyncWay way in Enum.GetValues<SyncWay>())
        {
            list.Follow(way);
            Assert.AreEqual(0, list.Items().Count, way.ToString());
        }

        // One folder inside the other: the inner one would be the outer one's extra folder, and deleted. A junction hides it.
        Put(@"nested\left\right\in.txt", "mine");
        LocalFilesTests.MakeJunction(Path.Combine(_directory, @"nested\right"), Path.Combine(_directory, @"nested\left\right"));
        IOException inside = await Assert.ThrowsExactlyAsync<IOException>(() => ReadAsync("nested"));
        Assert.AreEqual("one folder is inside the other", inside.Message);
        Put(@"around\right\left\in.txt", "mine");
        LocalFilesTests.MakeJunction(Path.Combine(_directory, @"around\left"), Path.Combine(_directory, @"around\right\left"));
        inside = await Assert.ThrowsExactlyAsync<IOException>(() => ReadAsync("around"));
        Assert.AreEqual("one folder is inside the other", inside.Message);
    }

    private static Task<IReadOnlyList<FileEntry>> Listed(params (string Name, FileKind Kind, int Hour)[] entries) => Task.FromResult<IReadOnlyList<FileEntry>>(
        [.. entries.Select(entry => new FileEntry(entry.Name, entry.Kind, 1, new DateTime(2026, 12, 1, 10 + entry.Hour, 0, 0, DateTimeKind.Utc), Hidden: false))]);

    private static string Chosen(SyncList list, SyncWay way, FileWork work)
    {
        list.Follow(way);
        return string.Join(' ', list.Items().Where(item => item.Work == work).Select(item => item.Entry.Name));
    }

    private async Task<SyncList> ReadAsync(string pair, FileFilter? skip = null)
    {
        var left = new SyncSide(Local: true, Path.Combine(_directory, pair, "left"), "the left side");
        var right = new SyncSide(Local: true, Path.Combine(_directory, pair, "right"), "the right side");
        SyncList list = await FolderSync.ReadAsync(left, right, inside: true, server: null!, new Progress<int>(), CancellationToken.None, skip: skip);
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
