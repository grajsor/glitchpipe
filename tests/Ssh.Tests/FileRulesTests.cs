using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class FileRulesTests
{
    [TestMethod]
    public void Overwrite_older_replaces_only_a_newer_file()
    {
        DateTime there = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        Assert.IsTrue(CopyQueue.IsNewer(there.AddSeconds(3), there), "3 s newer");
        Assert.IsFalse(CopyQueue.IsNewer(there.AddSeconds(2), there), "2 s is inside the margin");
        Assert.IsFalse(CopyQueue.IsNewer(there.AddSeconds(1), there), "1 s is inside the margin");
        Assert.IsFalse(CopyQueue.IsNewer(there, there), "the same time");
        Assert.IsFalse(CopyQueue.IsNewer(there.AddHours(-1), there), "older");
        Assert.IsFalse(CopyQueue.IsNewer(there.ToLocalTime(), there), "the same instant as local time");
        var report = new CopyReport(1, [new CopyProblem("a", "not newer"), new CopyProblem("b", "not newer")], [], false);
        Assert.AreEqual("1 copied · 2 skipped (not newer)", report.Summary);
    }

    [TestMethod]
    public void Folders_come_first()
    {
        var folder = new FileEntry("b", FileKind.Folder, 0, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), false);
        var a = new FileEntry("A.txt", FileKind.File, 10, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), false);
        var c = new FileEntry("c.txt", FileKind.File, 10, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), false);
        FileEntry[] entries = [a, c, folder];
        Assert.AreEqual("b,A.txt,c.txt", Names(entries, FileSort.Name, descending: false), "by name");
        Assert.AreEqual("b,c.txt,A.txt", Names(entries, FileSort.Name, descending: true), "by name, reversed");
        Assert.AreEqual("b,A.txt,c.txt", Names(entries, FileSort.Size, descending: false), "by size, ties by name");
        Assert.AreEqual("b,A.txt,c.txt", Names(entries, FileSort.Changed, descending: false), "by changed, ties by name");

        FileEntry[] owned = [a with { Owner = "zoe" }, c with { Owner = "bob" }, folder];
        Assert.AreEqual("b,c.txt,A.txt", Names(owned, FileSort.Owner, descending: false), "by owner");

        const string Line = "-rw-r--r--    1 bmr      domain users       10 Dec  4 16:00 a.txt";
        Assert.AreEqual(("bmr", "domain users"), FileText.Owners(Line, 10, "1000", "1001"), "a group with a space");
        Assert.AreEqual(("1000", "1001"), FileText.Owners(null, 10, "1000", "1001"), "no line");
        Assert.AreEqual(("1000", "1001"), FileText.Owners("a.txt", 10, "1000", "1001"), "another shape");
        Assert.AreEqual(("1000", "1001"), FileText.Owners(Line.Replace("bmr", "b\u001bm", StringComparison.Ordinal), 10, "1000", "1001"), "a control character");

        var now = new DateTime(2026, 12, 4, 16, 0, 0, DateTimeKind.Local);
        Assert.AreEqual("09:05", FileText.Changed(new DateTime(2026, 12, 4, 9, 5, 0, DateTimeKind.Local), now), "today");
        Assert.AreEqual("3 dec", FileText.Changed(new DateTime(2026, 12, 3, 9, 5, 0, DateTimeKind.Local), now), "within six months");
        Assert.AreEqual("2026", FileText.Changed(new DateTime(2026, 1, 3, 9, 5, 0, DateTimeKind.Local), now), "longer ago");
    }

    [TestMethod]
    [DataRow("a.txt", true)]
    [DataRow(".bashrc", true)]
    [DataRow("résumé", true)]
    [DataRow("console", true)]
    [DataRow("com0", true)]
    [DataRow("", false)]
    [DataRow(".", false)]
    [DataRow("..", false)]
    [DataRow(@"a\b", false)]
    [DataRow("a/b", false)]
    [DataRow("C:x", false)]
    [DataRow("x:y", false)]
    [DataRow("a*", false)]
    [DataRow("a?", false)]
    [DataRow("a\"", false)]
    [DataRow("a<", false)]
    [DataRow("a>", false)]
    [DataRow("a|", false)]
    [DataRow("a\u0007", false)]
    [DataRow("a.", false)]
    [DataRow("a ", false)]
    [DataRow("CON", false)]
    [DataRow("nul.txt", false)]
    [DataRow("Com1", false)]
    [DataRow("LPT9.log", false)]
    [DataRow("com¹", false)]
    public void Windows_names(string name, bool canHold)
    {
        Assert.AreEqual(canHold, FileNames.WindowsProblem(name) is null, name);
    }

    [TestMethod]
    [DataRow(0L, "0 B")]
    [DataRow(1023L, "1023 B")]
    [DataRow(1536L, "1.5 KB")]
    [DataRow(102760448L, "98 MB")]
    [DataRow(1288490189L, "1.2 GB")]
    public void Sizes(long bytes, string text)
    {
        Assert.AreEqual(text, FileText.Size(bytes));
    }

    [TestMethod]
    [DataRow(4, "4 s left")]
    [DataRow(130, "2 min left")]
    [DataRow(7300, "2 h left")]
    public void Time_left(int seconds, string text)
    {
        Assert.AreEqual(text, FileText.TimeLeft(TimeSpan.FromSeconds(seconds)));
    }

    [TestMethod]
    public void A_copy_backs_off_when_answers_slow_down()
    {
        var pace = new CopyPace();
        Assert.AreEqual(128 * 1024, pace.Limit, "starts at 128 KiB");
        for (int i = 0; i < 10; i++)
        {
            pace.Report(TimeSpan.FromMilliseconds(5));
        }

        Assert.AreEqual(CopyPace.Most, pace.Limit, "fast answers reach the most");
        int limit = pace.Limit;
        for (int i = 0; i < 8; i++)
        {
            pace.Report(TimeSpan.FromMilliseconds(400));
            int expected = Math.Max(CopyPace.Least, limit / 2);
            Assert.AreEqual(expected, pace.Limit, $"halves from {limit}");
            limit = expected;
        }

        Assert.AreEqual(CopyPace.Least, pace.Limit, "never below the least");
        pace.Report(TimeSpan.FromMilliseconds(5));
        Assert.IsTrue(pace.Limit > CopyPace.Least, "fast answers grow it again");
    }

    [TestMethod]
    public void The_fastest_answer_is_the_baseline()
    {
        var pace = new CopyPace();
        for (int i = 0; i < 10; i++)
        {
            pace.Report(TimeSpan.FromMilliseconds(180));
        }

        Assert.AreEqual(CopyPace.Most, pace.Limit, "a connection that is always slow still reaches the most");
    }

    [TestMethod]
    [DataRow(true, false, false, false, (int)FilesState.Connected)]
    [DataRow(true, true, false, false, (int)FilesState.Connected)]
    [DataRow(false, true, true, true, (int)FilesState.Gone)]
    [DataRow(false, false, false, true, (int)FilesState.Waiting)]
    [DataRow(false, false, true, true, (int)FilesState.Reopen)]
    [DataRow(false, false, true, false, (int)FilesState.Gone)]
    public void What_a_file_tab_does_next(bool filesOpen, bool terminalClosed, bool terminalConnected, bool sameServer, int expected)
    {
        Assert.AreEqual((FilesState)expected, FilesConnection.Next(filesOpen, terminalClosed, terminalConnected, sameServer));
    }

    [TestMethod]
    [DataRow(0, 0, 0, null, null)]
    [DataRow(1, 0, 0, "1 session open · close it?", "Close")]
    [DataRow(6, 0, 0, "6 sessions open · close all?", "Close All")]
    [DataRow(0, 1, 0, "1 copy running · stop it and close?", "Close")]
    [DataRow(2, 1, 0, "2 sessions open, 1 copy running · close all?", "Close All")]
    [DataRow(1, 0, 1, "1 session open, 1 edit not saved · save and close all?", "Save and Close")]
    [DataRow(0, 0, 2, "2 edits not saved · save and close all?", "Save and Close")]
    public void The_windows_close_question(int sessions, int copies, int edits, string? text, string? action)
    {
        (string Text, string Action)? question = CloseQuestions.ForWindow(sessions, copies, edits);
        if (text is null)
        {
            Assert.IsNull(question);
            return;
        }

        Assert.IsNotNull(question);
        Assert.AreEqual(text, question.Value.Text);
        Assert.AreEqual(action, question.Value.Action);
    }

    [TestMethod]
    public void The_copy_line_counts_the_whole_batch()
    {
        var one = new CopyProgress("a.txt", "/srv", 61, 100, 11 * 1024 * 1024);
        Assert.AreEqual(("a.txt → /srv", "61 % · 61 B of 100 B · 11.0 MB/s · 0 s left"), FileText.CopyRow(one, (_, _) => true), "one file: its own bytes");

        var many = new CopyProgress("b.bin", "/srv", 0, 10, 1, FileWork.Copy, FileNumber: 12, FileCount: 340,
            BatchDone: 1288490189, BatchTotal: 4294967296, BatchBytesPerSecond: 20 * 1024 * 1024);
        Assert.AreEqual(("b.bin → /srv", "30 % · file 12 of 340 · 1.2 of 4 GB · 20.0 MB/s · 2 min left"), FileText.CopyRow(many, (_, _) => true), "files: the whole batch");

        var tree = new CopyProgress("c.log", "/srv/logs", 0, 10, 1, FileWork.Copy, FileNumber: 12,
            BatchDone: 1288490189, BatchBytesPerSecond: 11 * 1024 * 1024);
        Assert.AreEqual(("c.log → /srv/logs", "file 12 · 1.2 GB so far · 11.0 MB/s"), FileText.CopyRow(tree, (_, _) => true), "folders: no invented total");

        var counted = new CopyProgress("d.log", "/srv/logs", 0, 10, 1, FileWork.Copy, FileNumber: 37, FileCount: 412,
            BatchDone: 1288490189, BatchTotal: 4294967296, BatchBytesPerSecond: 20 * 1024 * 1024);
        Assert.AreEqual(
            ("d.log → /srv/logs", "30 % · file 37 of 412 · 1.2 of 4 GB · 20.0 MB/s · 2 min left"),
            FileText.CopyRow(counted, (_, _) => true),
            "a folder's total is used once it arrives");

        var grew = new CopyProgress("e.log", "/srv/logs", 0, 10, 1, FileWork.Copy, FileNumber: 37, FileCount: 412,
            BatchDone: 2L * 1024 * 1024 * 1024, BatchTotal: 1024L * 1024 * 1024, BatchBytesPerSecond: 1024 * 1024);
        Assert.AreEqual(
            ("e.log → /srv/logs", "100 % · file 37 of 412 · 2 of 2 GB · 1.0 MB/s"),
            FileText.CopyRow(grew, (_, _) => true),
            "the total is never below what is copied, and then no time is left");

        var past = new CopyProgress("f.log", "/srv/logs", 0, 10, 1, FileWork.Copy, FileNumber: 40, FileCount: 37,
            BatchDone: 1024 * 1024, BatchTotal: 2 * 1024 * 1024, BatchBytesPerSecond: 1024 * 1024);
        Assert.AreEqual(
            ("f.log → /srv/logs", "50 % · file 37 of 37 · 1 MB of 2 MB · 1.0 MB/s · 1 s left"),
            FileText.CopyRow(past, (_, _) => true),
            "the number never passes the count");
    }

    [TestMethod]
    public void Names_are_shown_never_obeyed()
    {
        var progress = new CopyProgress("a\u202Eb\nc", "/srv/\u001b[31m", 61, 100, 11 * 1024 * 1024);
        Assert.AreEqual(("a\\u202Eb\\x0Ac → /srv/\\x1B[31m", "61 % · 61 B of 100 B · 11.0 MB/s · 0 s left"), FileText.CopyRow(progress, (_, _) => true), "the progress row");

        List<CopyProblem> problems = [.. Enumerable.Range(0, 21).Select(i => new CopyProblem($"n{i}\u202E", "gone\r\nnow"))];
        string[] lines = FileText.ProblemList(problems).Split('\n');
        Assert.AreEqual("n0\\u202E: gone\\x0D\\x0Anow", lines[0], "a tooltip line");
        Assert.AreEqual(21, lines.Length, "20 names, then the rest counted");
        Assert.AreEqual("and 1 more", lines[20]);

        var report = new CopyReport(0, [new CopyProblem("s", "no\nway")], [new CopyProblem("f\n\u001b[31m", "bad\rreason")], false);
        Assert.AreEqual("1 skipped (no\\x0Away) · 1 failed: f\\x0A\\x1B[31m: bad\\x0Dreason", report.Summary, "a copy's summary");

        var row = new FilePane.FileRow(new FileEntry("x\u202Ey\n", FileKind.Folder, 0, DateTime.MinValue, false), up: false, local: false, DateTime.Now);
        Assert.AreEqual("x\\u202Ey\\x0A/", row.Display, "a pane's row");
        var hebrew = new FilePane.FileRow(new FileEntry("שלום.txt", FileKind.File, 1, DateTime.MinValue, false), up: false, local: false, DateTime.Now);
        Assert.AreEqual("שלום.txt", hebrew.Display, "a right-to-left name is shown as it is");
    }

    private static string Names(IEnumerable<FileEntry> entries, FileSort by, bool descending) =>
        string.Join(",", FileEntry.Sorted(entries, by, descending).Select(entry => entry.Name));
}
