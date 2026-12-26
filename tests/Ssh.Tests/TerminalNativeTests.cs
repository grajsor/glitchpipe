using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Terminal.Wpf;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
[DoNotParallelize]
public sealed class TerminalNativeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void SetHistorySize_refuses_out_of_range()
    {
        Assert.IsFalse(TerminalNative.SetHistorySize(0));
        Assert.IsFalse(TerminalNative.SetHistorySize(1_000_001));
        Assert.IsTrue(TerminalNative.SetHistorySize(2_000));
        Assert.IsTrue(TerminalNative.SetHistorySize(9_001));
    }

    [TestMethod]
    public void A_history_size_applies_to_the_next_terminal()
    {
        using var host = Host.Start(2_000);
        int buffer = 0;
        using IDisposable subscription = host.Invoke(() => TerminalNative.Scrolled(
            host.Control,
            (_, _, size) => Volatile.Write(ref buffer, size)));
        host.Invoke(() => TerminalNative.SetSnapOnInput(host.Control, true));
        host.Output(string.Join("\r\n", Enumerable.Range(1, 6_000)) + "\r\n");
        WaitUntil(() => Volatile.Read(ref buffer) > 0);
        Assert.AreEqual(2_000 + host.Invoke(() => host.Control.Rows), Volatile.Read(ref buffer), 2, "2000 history + visible rows");
    }

    [TestMethod]
    public void Ris_and_erase_scrollback_empty_the_history()
    {
        using var host = Host.Start(9_001);
        host.Output(string.Join("\r\n", Enumerable.Range(1, 2_000).Select(i => $"w{i} x{i}")) + "\r\n");
        WaitStableScrollbar(host);
        ScrollToTop(host);
        Assert.AreEqual("w1", TopRowWord(host), "the history holds line 1");
        Assert.IsTrue(host.Invoke(() => TerminalNative.ScrolledBack(host.Control)) > 0, "there is history to erase");

        host.Output("\u001bc\u001b[3J");
        WaitUntil(() => host.Invoke(() => TerminalNative.ScrolledBack(host.Control)) == 0);
        ScrollToTop(host);
        Assert.AreNotEqual("w1", TopRowWord(host), "ESC [3J emptied the history");

        host.Output("\u001b(0\u001bcq");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        Assert.AreEqual("q", FirstCell(host), "RIS reset the character set: q is not the line-drawing glyph");
    }

    [TestMethod]
    public void Find_counts_steps_wraps_and_scrolls_the_match_into_view()
    {
        using var host = Host.Start(9_001);
        host.Output(string.Join("\r\n", Enumerable.Range(1, 3_000).Select(i =>
            i is 100 or 2_000 or 2_900 ? $"w{i} needle-{i}" : $"w{i} x{i}")) + "\r\n");
        WaitStableScrollbar(host);
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.ScrolledBack(host.Control)), "the view starts at the bottom");

        (int total, int first) = host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: false, caseSensitive: false, step: true));
        Assert.AreEqual(3, total, "three matches");

        var seen = new HashSet<int> { first };
        for (int i = 0; i < 2; i++)
        {
            seen.Add(host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: false, caseSensitive: false, step: true)).Current);
        }

        Assert.IsTrue(seen.SetEquals([0, 1, 2]), $"stepping visits every match: {string.Join(", ", seen)}");
        Assert.AreEqual(first, host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: false, caseSensitive: false, step: true)).Current, "a fourth step wraps to the first");

        // The match on line 100 is far up the history: finding it scrolls there.
        while (host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: false, caseSensitive: false, step: false)).Current != 0)
        {
            host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: false, caseSensitive: false, step: true));
        }

        // The bar follows every step above through the window's queue, and a plain Invoke reads ahead of that queue: it
        // could meet the place of an earlier step. Behind the queue the bar is where the last one left it.
        int back = host.Control.Dispatcher.Invoke(() => TerminalNative.ScrolledBack(host.Control), DispatcherPriority.Background);
        Assert.IsTrue(back > 2_000, $"the first match was scrolled into view: {back} lines back");

        Assert.AreEqual((0, 0), host.Invoke(() => TerminalNative.Find(host.Control, "NEEDLE", forward: false, caseSensitive: true, step: true)), "case-sensitive: no match");
        Assert.AreEqual(3, host.Invoke(() => TerminalNative.Find(host.Control, "NEEDLE", forward: false, caseSensitive: false, step: true)).Total, "case-insensitive: three");
        Assert.AreEqual((0, 0), host.Invoke(() => TerminalNative.Find(host.Control, "absent-text", forward: true, caseSensitive: false, step: true)), "no match");
    }

    [TestMethod]
    public void A_find_in_a_full_history_is_quick()
    {
        using var host = Host.Start(TerminalNative.MaxHistory);
        host.Output(string.Join("\r\n", Enumerable.Range(0, TerminalNative.MaxHistory).Select(i => $"line-{i}")) + "\r\n");
        WaitStableScrollbar(host);

        // Seven samples and a 250 ms budget: a loaded VM's slow moment moves a
        // sample or two, not the median, and the O(n^2) scan this guards takes
        // seconds (vetting M-7).
        string[] cases = ["line-31999", "Line-31999", "LINE-31999"];
        string[] texts = [.. Enumerable.Range(0, 7).Select(i => cases[i % cases.Length])];
        var times = new List<double>();
        foreach (string text in texts)
        {
            // The time is the native call's, measured on the dispatcher thread
            // itself: the budget is about the scan, not about the queue
            // (vetting M-7).
            (int total, int current, double ms) = host.Invoke(() =>
            {
                var watch = Stopwatch.StartNew();
                (int total, int current) = TerminalNative.Find(host.Control, text, forward: false, caseSensitive: false, step: false);
                watch.Stop();
                return (total, current, watch.Elapsed.TotalMilliseconds);
            });
            Assert.AreEqual(1, total, $"one match for {text}");
            Assert.AreEqual(0, current);
            times.Add(ms);
        }

        times.Sort();
        double median = times[times.Count / 2];
        TestContext.WriteLine($"find in {TerminalNative.MaxHistory} rows: {string.Join(", ", times.Select(time => $"{time:0.0} ms"))}; median {median:0.0} ms");
        Assert.IsTrue(median < 250, $"the find scan took {median:0.0} ms, over the 250 ms budget");
    }

    [TestMethod]
    public void Clearing_a_find_leaves_no_selection()
    {
        using var host = Host.Start(9_001);
        host.Output("alpha needle omega\r\nneedle again\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        Assert.AreEqual(2, host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: true, caseSensitive: false, step: true)).Total);

        host.Invoke(() => TerminalNative.ClearFind(host.Control));
        Assert.IsFalse(host.Invoke(() => TerminalNative.IsSelectionActive(host.Control)), "closing a find selects nothing");
        Assert.IsNull(host.Invoke(() => TerminalNative.GetSelection(host.Control)));
        Assert.AreEqual(2, host.Invoke(() => TerminalNative.Find(host.Control, "needle", forward: true, caseSensitive: false, step: true)).Total, "a new find starts over");
    }

    [TestMethod]
    public void Select_all_selects_the_history_too()
    {
        using var host = Host.Start(9_001);
        host.Output(string.Join("\r\n", Enumerable.Range(1, 500).Select(i => $"w{i}")) + "\r\nlast-line\r\n");
        WaitStableScrollbar(host);

        host.Invoke(() => TerminalNative.SelectAll(host.Control));
        Assert.IsTrue(host.Invoke(() => TerminalNative.IsSelectionActive(host.Control)));
        string selection = host.Invoke(() => TerminalNative.GetSelection(host.Control)) ?? string.Empty;
        StringAssert.StartsWith(selection, "w1\r\n", "the selection starts at the first history line");
        StringAssert.Contains(selection, "w500\r\nlast-line", "and reaches the last line");

        // One write prints at most 262,144 characters of macro text (PLAN.md 6): 1,310 of these 3,000 calls of 200.
        host.Output("\u001bc\u001b[3J\u001bP0;1;1!z!200;79;\u001b\\" + string.Concat(Enumerable.Repeat("\u001b[0*z", 3_000)));
        host.Invoke(() => TerminalNative.SelectAll(host.Control));
        Assert.AreEqual(262_000, host.Invoke(() => TerminalNative.GetSelection(host.Control))?.Count(c => c == 'y'), "one write's macro text is limited");

        // A full history whose lines wrap in a narrower window comes back whole, and the cursor keeps its row in a lower
        // window that gets higher again: a local tab's program goes on writing there (PLAN.md 6).
        host.Output("\u001bc\u001b[3J" + string.Join("\r\n", Enumerable.Range(1, 12_000).Select(i => $"w{i} {new string('x', 60)}")) + "\r\nprompt>");
        string before = AllText();
        host.Size(400, 600);
        host.Size(800, 600);
        string after = AllText();
        Assert.IsTrue(before == after, $"narrower and wider: {after.Count(c => c == '\n')} lines of {before.Count(c => c == '\n')} are left");
        host.Size(800, 300);
        string row = host.Answer("\u001b[6n");
        StringAssert.StartsWith(row, "\u001b[");
        host.Size(800, 600);
        Assert.AreEqual(row, host.Answer("\u001b[6n"), "the cursor's row, lower and higher");

        string AllText() => host.Invoke(() =>
        {
            TerminalNative.SelectAll(host.Control);
            return TerminalNative.TakeSelection(host.Control)?.TrimEnd() ?? string.Empty;
        });
    }

    [TestMethod]
    public void A_link_is_found_at_its_cells()
    {
        using var host = Host.Start(9_001);
        host.Output("see https://example.com/x now\r\n\u001b]8;;https://osc.example/y\u001b\\click\u001b]8;;\u001b\\ plain\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);

        Assert.IsNull(host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 6, 0)), "a plain URL is not a link until detection is on");
        Assert.AreEqual("https://osc.example/y", host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 2, 1)), "an OSC 8 link is always known");

        host.Invoke(() => TerminalNative.SetUrlDetection(host.Control, true));
        Assert.AreEqual("https://example.com/x", host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 6, 0)), "the URL's cells report it");
        Assert.AreEqual("https://example.com/x", host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 24, 0)), "its last cell too");
        Assert.IsNull(host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 1, 0)), "a plain word is not a link");
        Assert.IsNull(host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 8, 1)), "nor the text after the OSC 8 link");
        Assert.IsNull(host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, -1, 0)), "a cell left of the screen has none");
    }

    [TestMethod]
    public void Keywords_are_whole_words_case_ignored_and_cost_nothing_when_off()
    {
        using var host = Host.Start(9_001);
        host.Output("ERROR errors error: x[FAIL]y warning\r\n漢字 error\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        Assert.AreEqual("", host.Invoke(() => TerminalNative.KeywordSpans(host.Control)), "off: no spans");
        host.Output("more\r\n");
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.KeywordScans(host.Control, regex: false)), "off: no scan");
        host.Invoke(() => TerminalNative.SetKeywords(host.Control, "E74856\tw\terror\nE74856\tw\t[fail]\nF9F1A5\tw\twarn\nF9F1A5\tw\twarning"));
        Assert.AreEqual(
            "0,0,5,E74856;0,13,18,E74856;0,21,27,E74856;0,29,36,F9F1A5;1,5,10,E74856;",
            host.Invoke(() => TerminalNative.KeywordSpans(host.Control)),
            "ERROR, error (before its colon), [FAIL] inside x…y, warning over warn, and error after two wide characters; not errors");
        int scans = host.Invoke(() => TerminalNative.KeywordScans(host.Control, regex: false));
        _ = host.Invoke(() => TerminalNative.KeywordSpans(host.Control));
        Assert.AreEqual(scans, host.Invoke(() => TerminalNative.KeywordScans(host.Control, regex: false)), "a still screen is not scanned again");
        host.Invoke(() => TerminalNative.SetKeywords(host.Control, ""));
        Assert.AreEqual("", host.Invoke(() => TerminalNative.KeywordSpans(host.Control)), "off again");
    }

    [TestMethod]
    public void A_keyword_regex_is_found_by_its_timer_and_dropped_when_its_cells_change()
    {
        using var host = Host.Start(9_001);
        host.Output("disk at 91% used\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        host.Invoke(() => TerminalNative.SetKeywords(host.Control, "F9F1A5\tr\t\\d+% used"));
        WaitUntil(() => host.Invoke(() => TerminalNative.KeywordSpans(host.Control)) == "0,8,16,F9F1A5;");
        int found = host.Invoke(() => TerminalNative.KeywordScans(host.Control, regex: true));
        host.Output("\u001b[1;9Hxx");   // overwrite "91" in place
        // At once, before the rescan (its timer waits 100 ms): the kept hit's
        // cells no longer hold its text, so it is not drawn.
        string atOnce = host.Invoke(() => TerminalNative.KeywordSpans(host.Control));
        Assert.AreEqual(found, host.Invoke(() => TerminalNative.KeywordScans(host.Control, regex: true)), "read before the rescan");
        Assert.AreEqual("", atOnce, "the old hit goes as soon as its cells change");
        WaitUntil(() => host.Invoke(() => TerminalNative.KeywordScans(host.Control, regex: true)) > found);
        Assert.AreEqual("", host.Invoke(() => TerminalNative.KeywordSpans(host.Control)), "the rescan finds nothing in the new text");
    }

    [TestMethod]
    public void A_hovered_link_is_reported_and_moving_away_clears_it()
    {
        using var host = Host.Start(9_001);
        host.Output("see https://example.com/x now\r\n\u001b]8;;https://osc.example/y\u001b\\click\u001b]8;;\u001b\\ plain\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        host.Invoke(() => TerminalNative.SetUrlDetection(host.Control, true));

        Assert.AreEqual(HoveredLink.Detected, host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 6, 0)), "a detected URL under the pointer is a link");
        Assert.AreEqual(HoveredLink.Detected, host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 24, 0)), "its last cell too, the same link");
        Assert.AreEqual(HoveredLink.Osc8, host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 2, 1)), "an OSC 8 link under the pointer");
        Assert.AreEqual(HoveredLink.None, host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 1, 0)), "a plain word is not a link");
        Assert.AreEqual(HoveredLink.None, host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 8, 1)), "nor the text after the OSC 8 link");

        Assert.AreEqual(HoveredLink.Detected, host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 6, 0)), "back on the URL");
        host.Invoke(() => TerminalNative.ClearHoveredCell(host.Control));
        Assert.AreEqual("https://example.com/x", host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, 6, 0)), "clearing the hover leaves the link itself");

        // V24: an unchanged screen is not scanned again, however the pointer moves.
        int scans = host.Invoke(() => TerminalNative.PatternScans(host.Control));
        for (int column = 0; column < 30; column++)
        {
            host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, column, 0));
            host.Invoke(() => TerminalNative.HyperlinkAt(host.Control, column, 0));
        }

        Assert.AreEqual(scans, host.Invoke(() => TerminalNative.PatternScans(host.Control)), "an unchanged screen is not scanned again");

        // A changed screen is rescanned at most every 100 ms (vetting E-6): the
        // link printed later is found once the pointer moves after that.
        host.Output("more https://new.example/z\r\n");
        Assert.IsTrue(
            SpinWait.SpinUntil(() => host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 6, 2)) == HoveredLink.Detected, TimeSpan.FromSeconds(2)),
            "a link printed later is found");
        Assert.AreEqual(scans + 1, host.Invoke(() => TerminalNative.PatternScans(host.Control)), "one scan after the screen changed");

        // Output streaming under a moving pointer: a hover just after a scan uses
        // the patterns it built instead of scanning again (vetting E-6).
        var sinceScan = System.Diagnostics.Stopwatch.StartNew();
        host.Output("x\r\n");
        host.Invoke(() => TerminalNative.SetHoveredCell(host.Control, 7, 2));
        if (sinceScan.ElapsedMilliseconds < 80)
        {
            Assert.AreEqual(scans + 1, host.Invoke(() => TerminalNative.PatternScans(host.Control)), "a changed screen is not rescanned within 100 ms of the last scan");
        }
        else
        {
            Console.WriteLine($"the output and hover took {sinceScan.ElapsedMilliseconds} ms: the 100 ms window had passed, the throttle not checked");
        }
    }

    [TestMethod]
    public void Double_click_uses_the_set_delimiters_and_reading_leaves_the_selection()
    {
        using var host = Host.Start(9_001);
        host.Output("alpha beta-gamma delta\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        (int x, int y) = CellCenter(host, "beta-gamma", 1);

        host.DoubleClick(x, y);
        string? first = host.Invoke(() => TerminalNative.GetSelection(host.Control));
        Assert.AreEqual("beta-gamma", first);
        Assert.IsTrue(host.Invoke(() => TerminalNative.IsSelectionActive(host.Control)), "reading left the selection");

        host.Invoke(() =>
        {
            Assert.IsTrue(TerminalNative.SetWordDelimiters(host.Control, AppSettings.DefaultWordDelimiters));
        });
        Thread.Sleep((int)GetDoubleClickTime() + 100); // the system's double-click time, not a fixed 600 ms (vetting M-8)
        host.DoubleClick(x, y);
        Assert.AreEqual("gamma", host.Invoke(() => TerminalNative.GetSelection(host.Control)));
        Assert.AreEqual("gamma", host.Invoke(() => TerminalNative.GetSelection(host.Control)));
    }

    [TestMethod]
    public void Taking_the_selection_clears_it()
    {
        using var host = Host.Start(9_001);
        host.Output("alpha beta-gamma delta\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        (int x, int y) = CellCenter(host, "beta-gamma", 1);
        host.DoubleClick(x, y);

        Assert.AreEqual("beta-gamma", host.Invoke(() => TerminalNative.TakeSelection(host.Control)));
        Assert.IsFalse(host.Invoke(() => TerminalNative.IsSelectionActive(host.Control)), "taking the selection cleared it");
        Assert.IsNull(host.Invoke(() => TerminalNative.GetSelection(host.Control)), "nothing is left to read");
    }

    [TestMethod]
    [TestCategory("Benchmark")]
    public void History_memory_profile()
    {
        if (Environment.GetEnvironmentVariable("SSH_BENCH") != "1")
        {
            Assert.Inconclusive("set SSH_BENCH=1 and SSH_HISTORY_SIZE to one size");
        }

        string? size = Environment.GetEnvironmentVariable("SSH_HISTORY_SIZE");
        if (!int.TryParse(size, out int history))
        {
            Assert.Inconclusive("set SSH_HISTORY_SIZE to 10000, 32767 or 100000");
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long start = Process.GetCurrentProcess().PrivateMemorySize64;
        using var host = Host.Start(history);
        long empty = Process.GetCurrentProcess().PrivateMemorySize64;
        for (int written = 0; written < history + 30; written += 1_000)
        {
            int count = Math.Min(1_000, history + 30 - written);
            host.Output(string.Join("\r\n", Enumerable.Repeat(new string('x', 120), count)) + "\r\n");
        }

        Thread.Sleep(2_000);
        long full = Process.GetCurrentProcess().PrivateMemorySize64;
        TestContext.WriteLine(
            $"history {history}: empty +{(empty - start) / (1024.0 * 1024):0.0} MB, full +{(full - start) / (1024.0 * 1024):0.0} MB");
    }

    /// <summary>
    /// The native control's own output cost, without ssh or the fixture: plain
    /// and 256-colour text fed in 64 KiB chunks from a worker thread, as the
    /// reader thread feeds it. Compares builds of the DLL (BENCHMARKS.md,
    /// "Native output").
    /// </summary>
    [TestMethod]
    [TestCategory("Benchmark")]
    [DataRow("plain")]
    [DataRow("plain-keywords")]
    [DataRow("colour")]
    public void Native_output_throughput(string kind)
    {
        if (Environment.GetEnvironmentVariable("SSH_BENCH") != "1")
        {
            Assert.Inconclusive("set SSH_BENCH=1");
        }

        var text = new System.Text.StringBuilder();
        if (kind is "plain" or "plain-keywords")
        {
            // Every 50th line ends with a keyword, for both kinds, so the two
            // runs feed the same bytes.
            for (int i = 0; text.Length < 48 * 1024 * 1024; i++)
            {
                text.Append(i).Append(" the quick brown fox jumps over the lazy dog 0123456789 abcdefghijklmnopqrstuvwxyz");
                if (i % 50 == 0)
                {
                    text.Append(" error");
                }

                text.Append("\r\n");
            }
        }
        else
        {
            for (int i = 0; text.Length < 16 * 1024 * 1024; i++)
            {
                text.Append("\u001b[38;5;").Append(i % 256).Append('m').Append(i).Append(" coloured \u001b[48;5;")
                    .Append((i * 7) % 256).Append("mword\u001b[0m \u001b[1;3").Append(i % 8).Append("mbold\u001b[0m\r\n");
            }
        }

        string all = text.ToString();
        var chunks = new List<string>();
        for (int at = 0; at < all.Length; at += 64 * 1024)
        {
            chunks.Add(all.Substring(at, Math.Min(64 * 1024, all.Length - at)));
        }

        using var host = Host.Start(9_001);
        host.Output("warm up\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        if (kind == "plain-keywords")
        {
            host.Invoke(() => TerminalNative.SetKeywords(host.Control, "E74856\tw\terror\nE74856\tw\tfailed\nE74856\tw\tfatal\nF9F1A5\tw\twarning\nF9F1A5\tw\ttimeout"));
        }

        GC.Collect();
        using Process self = Process.GetCurrentProcess();
        TimeSpan cpuBefore = self.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var worker = new Thread(() =>
        {
            foreach (string chunk in chunks)
            {
                host.OutputHere(chunk);
            }
        });
        worker.Start();
        worker.Join();
        watch.Stop();
        self.Refresh();
        double cpu = (self.TotalProcessorTime - cpuBefore).TotalSeconds;
        double mb = all.Length / (1024.0 * 1024);
        TestContext.WriteLine(
            $"native {kind}: {mb:0} MB in {watch.Elapsed.TotalSeconds:0.000} s, {mb / watch.Elapsed.TotalSeconds:0.0} MB/s, CPU {cpu:0.00} s");
    }

    [TestMethod]
    [DataRow(9_001)]
    [DataRow(TerminalNative.MaxHistory)]
    public void The_top_of_a_full_history_scrolls_and_selects(int history)
    {
        using var host = Host.Start(history);
        int lines = history + 5_000;
        host.Output(string.Join("\r\n", Enumerable.Range(1, lines).Select(i => $"w{i} x{i}")) + "\r\n");
        WaitStableScrollbar(host);
        ScrollToTop(host);
        int rows = host.Invoke(() => host.Control.Rows);
        int expectedTop = TopAfterScrollToZero(lines, history, rows, clamp: false);
        string top = TopRowWord(host);
        Assert.IsTrue(
            Math.Abs(WordNumber(top) - expectedTop) <= 2,
            $"history {history}: top row '{top}', expected w{expectedTop} ± 2; {State(host, lines, history)}");

        host.Invoke(() => TerminalNative.ScrollToBottom(host.Control));
        int expectedBottom = lines + 2 - host.Invoke(() => host.Control.Rows);
        string bottom = TopRowWord(host);
        Assert.IsTrue(
            Math.Abs(WordNumber(bottom) - expectedBottom) <= 2,
            $"history {history}: bottom row '{bottom}', expected w{expectedBottom} ± 2; {State(host, lines, history)}");
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.ScrolledBack(host.Control)));
    }

    [TestMethod]
    public void The_controls_buffer_stops_at_32767_rows()
    {
        using var host = Host.Start(40_000);
        int lines = 45_000;
        host.Output(string.Join("\r\n", Enumerable.Range(1, lines).Select(i => $"w{i} x{i}")) + "\r\n");
        WaitStableScrollbar(host);
        ScrollToTop(host);
        int rows = host.Invoke(() => host.Control.Rows);
        int expectedTop = TopAfterScrollToZero(lines, 40_000, rows);
        string top = TopRowWord(host);
        Assert.IsTrue(
            Math.Abs(WordNumber(top) - expectedTop) <= 2,
            $"40,000 history: top row '{top}', expected w{expectedTop} ± 2; {State(host, lines, 40_000)}");

        host.Invoke(() => TerminalNative.ScrollToBottom(host.Control));
        int expectedBottom = lines + 2 - rows;
        string bottom = TopRowWord(host);
        Assert.IsTrue(
            Math.Abs(WordNumber(bottom) - expectedBottom) <= 2,
            $"40,000 history: bottom row '{bottom}', expected w{expectedBottom} ± 2; {State(host, lines, 40_000)}");
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.ScrolledBack(host.Control)));
    }

    [TestMethod]
    public void ScrollToBottom_moves_the_view_and_the_scrollbar()
    {
        using var host = Host.Start(9_001);
        int lines = 3_000;
        host.Output(string.Join("\r\n", Enumerable.Range(1, lines).Select(i => $"w{i} x{i}")) + "\r\n");
        WaitStableScrollbar(host);
        ScrollToTop(host);
        Assert.AreEqual("w1", TopRowWord(host), "everything is kept, so the top is w1");

        host.Invoke(() => TerminalNative.ScrollToBottom(host.Control));
        int expectedBottom = lines + 2 - host.Invoke(() => host.Control.Rows);
        string bottom = TopRowWord(host);
        Assert.IsTrue(
            Math.Abs(WordNumber(bottom) - expectedBottom) <= 2,
            $"bottom row '{bottom}', expected w{expectedBottom} ± 2; {State(host, lines, 9_001)}");
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.ScrolledBack(host.Control)), "at the bottom");
    }

    [TestMethod]
    public void SetSnapOnInput_accepts_both()
    {
        using var host = Host.Start(9_001);
        Assert.IsTrue(host.Invoke(() => TerminalNative.SetSnapOnInput(host.Control, true)));
        Assert.IsTrue(host.Invoke(() => TerminalNative.SetSnapOnInput(host.Control, false)));
    }

    private static ScrollBar Scrollbar(TerminalControl control) =>
        (ScrollBar)typeof(TerminalControl)
            .GetField("scrollbar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(control)!;

    private static double ScrollbarMaximum(TerminalControl control) => Scrollbar(control).Maximum;

    private static int TopAfterScrollToZero(int lines, int history, int rows, bool clamp = true)
    {
        int kept = clamp ? Math.Min(history + rows, 32_767) : history + rows;
        return lines + 2 - kept;
    }

    private static int WordNumber(string word) =>
        Regex.Match(word, @"^w(\d+)$") is { Success: true } match
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : -1;

    private static void ScrollToTop(Host host) => host.Invoke(() =>
    {
        TerminalUserScroll(TerminalNative.Handle(host.Control), 0);
        Scrollbar(host.Control).Value = 0;
    });

    private static void WaitStableScrollbar(Host host)
    {
        var watch = Stopwatch.StartNew();
        double last = -1;
        long stableSince = -1;
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            double now = host.Invoke(() => ScrollbarMaximum(host.Control));
            if (now != last)
            {
                last = now;
                stableSince = watch.ElapsedMilliseconds;
            }
            else if (stableSince >= 0 && watch.ElapsedMilliseconds - stableSince >= 300 && now > 0)
            {
                return;
            }

            Thread.Sleep(50);
        }

        Assert.Fail($"scrollbar maximum did not stabilize (last {last:0})");
    }

    private static string State(Host host, int lines, int history) => host.Invoke(() =>
    {
        TerminalControl control = host.Control;
        double controlDpi = VisualTreeHelper.GetDpi(control).DpiScaleX;
        double windowDpi = GetDpiForWindow(TerminalNative.Hwnd(control)) / 96.0;
        ScrollBar bar = Scrollbar(control);
        return $"L {lines}, H {history}, R {control.Rows}, K {Math.Min(history + control.Rows, 32_767)}, " +
            $"max {bar.Maximum:0}, value {bar.Value:0}, columns {control.Columns}, " +
            $"size {control.ActualWidth:0}×{control.ActualHeight:0}, dpi {controlDpi:0.##}/{windowDpi:0.##}";
    });

    /// <summary>
    /// A double-click on a host whose last one is still inside the system's
    /// double-click time would join it as a triple click; a host that has had
    /// no click for longer needs no sleep at all (vetting M-9).
    /// </summary>
    private static readonly object DoubleClickGate = new();
    private static readonly Dictionary<Host, long> LastDoubleClick = [];

    private static void WaitForDoubleClickGap(Host host, bool after)
    {
        int gap = (int)GetDoubleClickTime() + 100;
        long now = Environment.TickCount64;
        lock (DoubleClickGate)
        {
            if (after)
            {
                LastDoubleClick[host] = now;
                return;
            }

            if (!LastDoubleClick.TryGetValue(host, out long last))
            {
                return;
            }

            long wait = last + gap - now;
            if (wait > 0)
            {
                Thread.Sleep((int)Math.Min(wait, gap));
            }
        }
    }

    private static string TopRowWord(Host host)
    {
        host.Invoke(() => TerminalNative.SetWordDelimiters(host.Control, AppSettings.DefaultWordDelimiters));
        WaitForDoubleClickGap(host, after: false);
        (int x, int y) = host.Invoke(() => CellAt(host, 1, 0));
        host.DoubleClick(x, y);
        WaitForDoubleClickGap(host, after: true);
        return host.Invoke(() => TerminalNative.GetSelection(host.Control)) ?? string.Empty;
    }

    private static string FirstCell(Host host)
    {
        host.Invoke(() => TerminalNative.SetWordDelimiters(host.Control, AppSettings.DefaultWordDelimiters));
        WaitForDoubleClickGap(host, after: false);
        (int x, int y) = host.Invoke(() => CellAt(host, 0, 0));
        host.DoubleClick(x, y);
        WaitForDoubleClickGap(host, after: true);
        return host.Invoke(() => TerminalNative.GetSelection(host.Control)) ?? string.Empty;
    }

    private static (int X, int Y) CellAt(Host host, int column, int row)    {
        TerminalControl control = host.Control;
        double controlScale = VisualTreeHelper.GetDpi(control).DpiScaleX;
        double windowScale = GetDpiForWindow(TerminalNative.Hwnd(control)) / 96.0;
        double scale = Math.Abs(controlScale - windowScale) > 0.01 && windowScale > 0 ? windowScale : controlScale;
        int x = (int)((column + 0.5) * control.ActualWidth / Math.Max(1, control.Columns) * scale);
        int y = (int)((row + 0.5) * control.ActualHeight / Math.Max(1, control.Rows) * scale);
        return (x, y);
    }

    [DllImport("Microsoft.Terminal.Control.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern void TerminalUserScroll(IntPtr terminal, int viewTop);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static (int X, int Y) CellCenter(Host host, string word, int occurrence)
    {
        return host.Invoke(() =>
        {
            TerminalControl control = host.Control;
            double scale = VisualTreeHelper.GetDpi(control).DpiScaleX;
            int start = Math.Max(0, IndexOfWord(word, occurrence));
            int column = start + word.Length / 2;
            int x = (int)((column + 0.5) * control.ActualWidth / Math.Max(1, control.Columns) * scale);
            int y = (int)(0.5 * control.ActualHeight / Math.Max(1, control.Rows) * scale);
            return (x, y);
        });
    }

    private static int IndexOfWord(string word, int occurrence)
    {
        int index = -1;
        for (int i = 0; i <= occurrence; i++)
        {
            index = word.Length == 0 ? 0 : index + 1 + "alpha beta-gamma delta".IndexOf(word, index + 1, StringComparison.Ordinal);
        }

        return Math.Max(0, index);
    }

    private static void WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            Thread.Sleep(50);
        }

        Assert.IsTrue(condition());
    }

    private sealed class Host : IDisposable
    {
        private readonly Thread _thread;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Dispatcher _dispatcher = null!;
        private Window _window = null!;
        private FakeConnection _connection = null!;

        private Host()
        {
            _thread = new Thread(Run) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
        }

        public TerminalControl Control { get; private set; } = null!;

        public static Host Start(int history)
        {
            Assert.IsTrue(TerminalNative.SetHistorySize(history));
            var host = new Host();
            host._thread.Start();
            Assert.IsTrue(host._ready.Task.Wait(TimeSpan.FromSeconds(10)), "the terminal window did not start");
            return host;
        }

        public T Invoke<T>(Func<T> action) => _dispatcher.Invoke(action);

        public void Invoke(Action action) => _dispatcher.Invoke(action);

        public void Output(string text) => _dispatcher.Invoke(() => _connection.Raise(text));

        /// <summary>What the terminal answers to a query.</summary>
        public string Answer(string query)
        {
            _connection.Input = string.Empty;
            Output(query);
            WaitUntil(() => _connection.Input.Length > 0);
            return _connection.Input;
        }

        /// <summary>Gives the window another size and waits until the terminal has it.</summary>
        public void Size(double width, double height)
        {
            (int Columns, int Rows) old = Invoke(() => (Control.Columns, Control.Rows));
            Invoke(() => (_window.Width, _window.Height) = (width, height));
            WaitUntil(() => Invoke(() => (Control.Columns, Control.Rows)) != old);
        }

        /// <summary>Raises the output on the calling thread, as the app's reader thread does.</summary>
        public void OutputHere(string text) => _connection.Raise(text);

        public void DoubleClick(int x, int y)
        {
            _dispatcher.Invoke(() =>
            {
                IntPtr hwnd = TerminalNative.Hwnd(Control);
                nint point = (nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
                for (int i = 0; i < 2; i++)
                {
                    _ = PostMessage(hwnd, 0x0201, 1, point);
                    _ = PostMessage(hwnd, 0x0202, 0, point);
                }
            });
            Thread.Sleep(100);
        }

        public void Dispose()
        {
            _dispatcher.Invoke(() =>
            {
                _window.Close();
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            });
            _thread.Join(TimeSpan.FromSeconds(5));
            Assert.IsTrue(TerminalNative.SetHistorySize(9_001), "restore the process-wide history");
        }

        private void Run()
        {
            try
            {
                _dispatcher = Dispatcher.CurrentDispatcher;
                _window = new Window
                {
                    Width = 800,
                    Height = 600,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32_000,
                    Top = -32_000,
                };
                Control = new TerminalControl();
                _connection = new FakeConnection();
                Control.Connection = _connection;
                _window.Content = Control;
                _window.Show();
                _dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                _ready.SetResult();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                _ready.TrySetException(ex);
            }
        }

        private sealed class FakeConnection : ITerminalConnection
        {
            public event EventHandler<TerminalOutputEventArgs>? TerminalOutput;

            public volatile string Input = string.Empty;

            public void Raise(string text) => TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(text));

            public void Start()
            {
            }

            public void WriteInput(string data) => Input += data;

            public void Resize(uint rows, uint columns)
            {
            }

            public void Close()
            {
            }
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);
    }
}
