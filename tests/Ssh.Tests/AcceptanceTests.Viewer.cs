using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Ssh.App;

namespace Ssh.Tests;

// The window tests: the file viewer.
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task The_viewer_covers_the_panes_and_follows_the_window()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(Path.Combine(local, "folder"));
        File.WriteAllBytes(Path.Combine(local, "art.nfo"), [0xDB, 0xDB, 0xB2, 0xB1, 0xB0, 0x20, 0xC4, 0xC4, 0x0D, 0x0A, 0x73, 0x63, 0x65, 0x6E, 0x65, 0x0D, 0x0A]);
        File.WriteAllText(Path.Combine(local, "here.txt"), "local-ok");
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-view-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}'");
        try
        {
            await OpenFilesTabAsync(app);
            app.Resize(900, 520);
            await NavigateAsync(app, "LocalPath", local, "art.nfo");
            await NavigateAsync(app, "RemotePath", remote);
            await WaitRowAsync(app, "LocalFiles", "art.nfo");
            Rect localList = app.Get("LocalPane").Current.BoundingRectangle;
            Rect remoteList = app.Get("RemotePane").Current.BoundingRectangle;
            SelectRow(app, "LocalFiles", "art.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the viewer");
            Assert.AreEqual("██▓▒░ ──\nscene", app.Value("ViewerText"), "the cp437 art and its line");
            Assert.AreEqual($"art.nfo · {FileText.Size(17)} · 100 % · cp437 · wrap off", app.Text("StatusLine"), "the viewer's status");
            Assert.AreEqual("Esc Close", app.Get("ViewerClose").Current.Name);
            Assert.AreEqual("W Wrap", app.Get("ViewerWrap").Current.Name);
            Assert.AreEqual("E cp437", app.Get("ViewerEncoding").Current.Name);

            Rect viewer = app.Get("ViewerText").Current.BoundingRectangle;
            Rect close = app.Get("ViewerClose").Current.BoundingRectangle;
            Rect wrap = app.Get("ViewerWrap").Current.BoundingRectangle;
            Rect encoding = app.Get("ViewerEncoding").Current.BoundingRectangle;
            Rect keys = Rect.Union(Rect.Union(close, wrap), encoding);
            Rect status = app.Get("StatusLine").Current.BoundingRectangle;
            Assert.IsTrue(
                viewer.Left <= localList.Left + 1 && viewer.Top <= localList.Top + 1 &&
                viewer.Right >= remoteList.Right - 1 && viewer.Bottom > localList.Bottom,
                $"the viewer covers the panes: {viewer} over {localList}/{remoteList}");
            Assert.IsTrue(keys.Bottom <= status.Top + 1, $"the key row ends above the status: {keys} vs {status}");
            Rect window = app.Window.Current.BoundingRectangle;
            foreach (Rect button in new[] { close, wrap, encoding })
            {
                Assert.IsTrue(button.Left >= window.Left && button.Right <= window.Right && button.Top >= window.Top && button.Bottom <= window.Bottom, $"the button is in the window: {button} in {window}");
            }

            app.Resize(1000, 600);
            await AppDriver.WaitAsync(
                () =>
                {
                    Rect resized = app.Get("ViewerText").Current.BoundingRectangle;
                    Rect local = app.Get("LocalPane").Current.BoundingRectangle;
                    Rect remote = app.Get("RemotePane").Current.BoundingRectangle;
                    return Math.Abs(resized.Left - local.Left) <= 1 && Math.Abs(resized.Top - local.Top) <= 1 && Math.Abs(resized.Right - remote.Right) <= 1;
                },
                Short,
                "the viewer follows a resize");

            Rect beforeMoveWindow = app.Window.Current.BoundingRectangle;
            Rect beforeMoveViewer = app.Get("ViewerText").Current.BoundingRectangle;
            ((TransformPattern)app.Window.GetCurrentPattern(TransformPattern.Pattern)).Move(beforeMoveWindow.Left + 40, beforeMoveWindow.Top + 30);
            await AppDriver.WaitAsync(
                () =>
                {
                    Rect moved = app.Get("ViewerText").Current.BoundingRectangle;
                    Rect windowNow = app.Window.Current.BoundingRectangle;
                    return Math.Abs((moved.Left - beforeMoveViewer.Left) - (windowNow.Left - beforeMoveWindow.Left)) <= 1 &&
                        Math.Abs((moved.Top - beforeMoveViewer.Top) - (windowNow.Top - beforeMoveWindow.Top)) <= 1;
                },
                Short,
                "the viewer follows the window");

            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "the viewer leaves with its tab");
            AppDriver.Click(app.Pills()[1]);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText") && app.Value("ViewerText") == "██▓▒░ ──\nscene", Short, "and comes back with it");

            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Escape closes the viewer");
            await AppDriver.WaitAsync(() => app.Find("LocalFiles") is not null, Short, "the panes are reachable again");
            Assert.IsTrue(app.IsShown("RemoteFiles"), "the panes are back");
            Assert.IsTrue(IsSelected(app, "LocalFiles", "art.nfo"), "the selection stays");
            await AppDriver.WaitAsync(() => HasFocus(app, "LocalFiles", "art.nfo"), Short, "the file's row has the keyboard again");

            SelectRow(app, "LocalFiles", "here.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the second viewer");
            Assert.AreEqual("local-ok", app.Value("ViewerText"));
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes it");

            SelectRow(app, "LocalFiles", "folder\\");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => VisibleStatus(app) == "only a file can be viewed", Short, "a folder is not viewed");

            SelectRow(app, "LocalFiles", "art.nfo");
            await app.OpenContextMenuAsync(Row(app, "LocalFiles", "art.nfo"));
            AppDriver.Click(await app.WaitMenuItemAsync("View", Short));
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the row menu's View");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "F3 closes it");
        }
        finally
        {
            await RemoveOnFixtureAsync(remote);
        }
    }

    [TestMethod]
    public async Task F3_views_a_file_in_the_file_tab()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 5,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "modern", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-view-{Guid.NewGuid():N}";
        await page.RunAsync(
            $"mkdir -p '{remote}' && printf '\\333\\333\\262\\261\\260 \\304\\304\\r\\nscene\\r\\n' > '{remote}/art.nfo' && " +
            $"seq -f 'line-%03g' 1 300 > '{remote}/long.txt' && " +
            $"seq -f 'line-%04g' 1 2000 | sed 's/$/ {new string('0', 90)}/' > '{remote}/rows.nfo' && " +
            $"seq -s '' 1 120 > '{remote}/wide.txt' && " +
            $"printf x > '{remote}/secret.txt' && chmod 000 '{remote}/secret.txt' && " +
            $"head -c 41943040 /dev/zero | tr '\\0' 'x' > '{remote}/big.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", remote, "art.nfo");

            SelectRow(app, "RemoteFiles", "art.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the viewer");
            Assert.AreEqual("██▓▒░ ──\nscene", app.Value("ViewerText"), "the server art in cp437");
            Assert.AreEqual($"art.nfo · {FileText.Size(17)} · 100 % · cp437 · wrap off", app.Text("StatusLine"), "the server file's status");

            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("windows-1252", StringComparison.Ordinal), Short, "E goes to 1252");
            Assert.IsFalse(app.Value("ViewerText").Contains('█'), "the art is not cp437 now");
            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("utf-8", StringComparison.Ordinal), Short, "E goes to utf-8");
            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("cp437", StringComparison.Ordinal), Short, "E comes back to cp437");
            Assert.AreEqual("██▓▒░ ──\nscene", app.Value("ViewerText"), "the art again");

            await app.KeyAsync(0x1B);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Escape closes it");
            Assert.IsTrue(IsSelected(app, "RemoteFiles", "art.nfo"), "the server row is still selected");
            await AppDriver.WaitAsync(() => HasFocus(app, "RemoteFiles", "art.nfo"), Short, "the server file's row has the keyboard again");

            await WaitRowAsync(app, "RemoteFiles", "long.txt");
            SelectRow(app, "RemoteFiles", "long.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the long file");
            Assert.IsTrue(app.Value("ViewerText").StartsWith("line-001", StringComparison.Ordinal), "starts at the top");
            StringAssert.Contains(app.Text("StatusLine"), "utf-8 · wrap on");
            await app.KeyAsync(0x23);
            await AppDriver.WaitAsync(() => app.Value("ViewerText").EndsWith("line-300", StringComparison.Ordinal), Short, "End reaches the last line");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("100 %", StringComparison.Ordinal), Short, "End is the whole file");
            await app.KeyAsync(0x24);
            await AppDriver.WaitAsync(() => app.Value("ViewerText").StartsWith("line-001", StringComparison.Ordinal), Short, "Home goes back");
            Assert.IsFalse(app.Text("StatusLine").Contains("100 %", StringComparison.Ordinal), "Home is not the end");
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes it");


            await WaitRowAsync(app, "RemoteFiles", "rows.nfo");
            SelectRow(app, "RemoteFiles", "rows.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the rows file");
            for (int press = 0; press < 40; press++)
            {
                await app.KeyAsync(0x22);
            }

            int firstRow = 0;
            await AppDriver.WaitAsync(
                () =>
                {
                    string[] shown = app.Value("ViewerText").Split('\n');
                    return shown.Length > 0 && shown[0].Length >= 9 && shown[0].StartsWith("line-", StringComparison.Ordinal) &&
                        int.TryParse(shown[0][5..9], out firstRow) && firstRow > 649;
                },
                TimeSpan.FromSeconds(30), // 40 queued pages at ~250 ms each on 100-column rows (the 2026-12-14 slow-test findings, E3)
                "past the first 64 KiB");
            string[] rowLines = app.Value("ViewerText").Split('\n');
            for (int at = 0; at < rowLines.Length; at++)
            {
                Assert.IsTrue(rowLines[at].StartsWith("line-", StringComparison.Ordinal), $"line {at} keeps its text");
                Assert.AreEqual(firstRow + at, int.Parse(rowLines[at][5..9], System.Globalization.CultureInfo.InvariantCulture), "no line is lost at a piece's edge");
            }

            for (int press = 0; press < 40; press++)
            {
                await app.KeyAsync(0x21);
            }

            await AppDriver.WaitAsync(
                () => app.Value("ViewerText").StartsWith("line-0001", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30), // 40 queued pages at ~250 ms each on 100-column rows (the 2026-12-14 slow-test findings, E3)
                "PgUp comes back to the top");

            // The scroll bar: shown for a file longer than the screen, at the
            // top now, and setting it goes to that place in the file.
            Assert.IsTrue(app.IsShown("ViewerScroll"), "a long file has a scroll bar");
            var bar = (RangeValuePattern)app.Get("ViewerScroll").GetCurrentPattern(RangeValuePattern.Pattern);
            Assert.AreEqual(0, bar.Current.Value, "the bar is at the top");
            AutomationElement thumb = app.Get("ViewerScroll").FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Thumb))
                ?? throw new AssertFailedException("the viewer's scroll bar has no thumb");
            double viewerScale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Assert.IsTrue(thumb.Current.BoundingRectangle.Height >= (56 * viewerScale) - 1, $"the thumb is at least 56 px in a long file: {thumb.Current.BoundingRectangle}");
            double thumbFirst = thumb.Current.BoundingRectangle.Height;
            bar.SetValue(Math.Floor(bar.Current.Maximum / 2));
            await AppDriver.WaitAsync(
                () => app.Value("ViewerText").Length >= 9 && int.TryParse(app.Value("ViewerText")[5..9], out int middle) && middle is > 900 and < 1100,
                TimeSpan.FromSeconds(10),
                "the bar at its middle shows the file's middle");
            double thumbAtTop = thumbFirst;
            Assert.AreEqual(thumbAtTop, thumb.Current.BoundingRectangle.Height, 1, "the thumb keeps its length in the middle");
            bar.SetValue(bar.Current.Maximum);
            await AppDriver.WaitAsync(
                () =>
                {
                    string[] shown = app.Value("ViewerText").Split('\n');
                    return shown.Length > 5 && shown[^1].StartsWith("line-2000", StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10),
                "the bar at its end shows the last line at the bottom, not alone at the top");
            Assert.AreEqual(thumbAtTop, thumb.Current.BoundingRectangle.Height, 1, "the thumb keeps its length at the end");
            await app.KeyAsync(0x24);
            await AppDriver.WaitAsync(
                () => app.Value("ViewerText").StartsWith("line-0001", StringComparison.Ordinal) &&
                    ((RangeValuePattern)app.Get("ViewerScroll").GetCurrentPattern(RangeValuePattern.Pattern)).Current.Value == 0,
                TimeSpan.FromSeconds(10),
                "Home, and the bar follows the keys");

            // A drag over the text selects it; Ctrl+C copies it with CR LF.
            SetClipboardText("before-viewer-copy");
            await app.DragAsync(app.Get("ViewerText"), 120, 60);
            await app.ChordAsync(0x43, ctrl: true);
            await AppDriver.WaitAsync(() => ClipboardText() is { Length: > 0 } copied && copied != "before-viewer-copy", Short, "Ctrl+C copies the selection");
            string copiedText = ClipboardText()!;
            StringAssert.Contains(copiedText, "\r\n", "more than one line was selected");
            StringAssert.Contains(app.Value("ViewerText").Replace("\n", "\r\n", StringComparison.Ordinal), copiedText, "what was copied is what is shown");
            await app.KeyAsync(0x45);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("cp437", StringComparison.Ordinal), Short, "E stays cp437");
            await app.KeyAsync(0x23);
            await AppDriver.WaitAsync(
                () =>
                {
                    string[] shown = app.Value("ViewerText").Split('\n');
                    return shown.Length > 1 && shown[^1].StartsWith("line-2000", StringComparison.Ordinal);
                },
                Short,
                "End shows a screenful from the last line");
            StringAssert.Contains(app.Text("StatusLine"), "cp437");
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes the rows");

            string wide = string.Concat(Enumerable.Range(1, 120));
            await WaitRowAsync(app, "RemoteFiles", "wide.txt");
            SelectRow(app, "RemoteFiles", "wide.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "the wide file");
            StringAssert.Contains(app.Text("StatusLine"), "wrap on");
            string[] wrapped = app.Value("ViewerText").Split('\n');
            Assert.IsTrue(wrapped.Length >= 2, "the wide line wraps");
            Assert.AreEqual(wide, string.Concat(wrapped), "wrapping loses no character");
            await app.KeyAsync(0x57);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("wrap off", StringComparison.Ordinal), Short, "W turns wrap off");
            string unwrapped = app.Value("ViewerText");
            Assert.AreEqual(1, unwrapped.Split('\n').Length, "one line without wrap");
            Assert.IsTrue(unwrapped.Length < wide.Length, "cut at the viewer's width");
            Assert.IsTrue(wide.StartsWith(unwrapped, StringComparison.Ordinal), "and a prefix of it");
            await app.KeyAsync(0x27);
            await AppDriver.WaitAsync(
                () => wide[8..].StartsWith(app.Value("ViewerText"), StringComparison.Ordinal),
                Short,
                "Right scrolls eight columns");
            await app.KeyAsync(0x25);
            await AppDriver.WaitAsync(() => app.Value("ViewerText").StartsWith("1234", StringComparison.Ordinal), Short, "Left comes back");
            await app.KeyAsync(0x51);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "Q closes the wide file");

            await WaitRowAsync(app, "RemoteFiles", "secret.txt");
            SelectRow(app, "RemoteFiles", "secret.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("secret.txt: ", StringComparison.Ordinal), Short, "a file that cannot be read says so");
            Assert.IsFalse(app.IsShown("ViewerText"), "and the viewer is not shown");
            Assert.IsFalse(app.HasExited, "the app survives it");
            SelectRow(app, "RemoteFiles", "art.nfo");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), Short, "a good file still opens");
            Assert.IsFalse(app.IsShown("ViewerScroll"), "a file that fits has no scroll bar");
            await app.KeyAsync(0x1B);

            await WaitRowAsync(app, "RemoteFiles", "big.txt");
            SelectRow(app, "RemoteFiles", "big.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(
                () => app.IsShown("ViewerText") && app.Value("ViewerText").StartsWith("xxxx", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5),
                "the 40 MB file opens without reading it and shows its first bytes");
            await app.KeyAsync(0x23);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains("100 %", StringComparison.Ordinal), TimeSpan.FromSeconds(5), "End of the big file");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => !app.IsShown("ViewerText"), Short, "F3 closes it");
        }
        finally
        {
            await RemoveOnFixtureAsync(remote);
        }
    }
}
