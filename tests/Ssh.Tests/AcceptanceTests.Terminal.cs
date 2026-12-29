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

// The window tests: typing, copying, links, find, fonts and what a program shows.
public sealed partial class AcceptanceTests
{
    // ============================================================ terminal

    private static readonly string[] Ansi16 =
    [
        "#000000", "#CD0000", "#00CD00", "#CDCD00", "#0000EE", "#CD00CD", "#00CDCD", "#E5E5E5",
        "#7F7F7F", "#FF0000", "#00FF00", "#FFFF00", "#5C5CFF", "#FF00FF", "#00FFFF", "#FFFFFF",
    ];

    private static string Xterm256(int index)
    {
        if (index < 16)
        {
            return Ansi16[index];
        }

        if (index >= 232)
        {
            int grey = 8 + (10 * (index - 232));
            return $"#{grey:X2}{grey:X2}{grey:X2}";
        }

        int[] levels = [0, 95, 135, 175, 215, 255];
        int cube = index - 16;
        return $"#{levels[cube / 36]:X2}{levels[cube / 6 % 6]:X2}{levels[cube % 6]:X2}";
    }

    [TestMethod]
    public async Task Connected_tab_colours_double_clicks_and_paste_size()
    {
        // Part 1: Ansi_256_and_truecolor_render_exactly
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            {
            await page.RunAsync(
                "clear; for i in 0 1 2 3 4 5 6 7; do printf \"\\e[4${i}m  \"; done; printf \"\\e[0m\\n\"; " +
                "for i in 0 1 2 3 4 5 6 7; do printf \"\\e[10${i}m  \"; done; printf \"\\e[0m\\n\"; echo pal-$((1+1))");
            await page.WaitForAsync("pal-2");
            // The buffer holds the text before a software renderer paints it:
            // read until the last swatch is painted, then check every one.
            TerminalPixels shot = await PixelsAsync(
                () => page.CaptureAsync("pal-2", 0, 2).GetAwaiter().GetResult(),
                s => s.Cell(14, 1) == Ansi16[15],
                "the palette is painted");
            for (int i = 0; i < 16; i++)
            {
                Assert.AreEqual(Ansi16[i], shot.Cell(2 * (i % 8), i / 8), $"ANSI colour {i}");
            }

            await page.RunAsync("clear; for i in $(seq 0 255); do printf \"\\e[48;5;${i}m \"; done; printf \"\\e[0m\\n\"; echo cube-$((2+2))");
            await page.WaitForAsync("cube-4");
            int columns = Grid(app).Columns;
            shot = await PixelsAsync(
                () => page.CaptureAsync("cube-4", 0, (255 / columns) + 1).GetAwaiter().GetResult(),
                s => s.Cell(255 % columns, 255 / columns) == Xterm256(255),
                "the 256 colours are painted");
            for (int i = 0; i < 256; i++)
            {
                Assert.AreEqual(Xterm256(i), shot.Cell(i % columns, i / columns), $"256-colour index {i}");
            }

            await page.RunAsync(
                "clear; awk 'BEGIN{for(i=0;i<80;i++)printf \"\\033[48;2;%d;%d;%dm \",i*3,255-i*3,128;print \"\\033[0m\"}'; " +
                "printf '\\e[38;2;255;100;0mTRUE\\e[0m\\n'; echo grad-$((3+3))");
            await page.WaitForAsync("grad-6");
            shot = await PixelsAsync(
                () => page.CaptureAsync("grad-6", 0, 2).GetAwaiter().GetResult(),
                s => s.Cell(79, 0) == $"#{79 * 3:X2}{255 - (79 * 3):X2}80" && HasOrange(s), // two lines, sometimes painted one after the other (nightly 892)
                "the gradient and TRUE's orange are painted");
            for (int i = 0; i < 80; i++)
            {
                Assert.AreEqual($"#{i * 3:X2}{255 - (i * 3):X2}80", shot.Cell(i, 0), $"24-bit cell {i}");
            }

            // Glyph strokes of TRUE (row 1) are drawn in the exact 24-bit colour.
            Assert.IsTrue(HasOrange(shot), "TRUE is pure orange");
            static bool HasOrange(TerminalPixels pixels) => Enumerable.Range(0, 4).SelectMany(c => pixels.CellPixels(c, 1)).Contains("#FF6400");
            }

            // Part 2: A_double_click_leaves_the_word_selected
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            await page.RunAsync("clear; printf 'alpha%s beta-gamma delta\\n' ''");
            await page.WaitForAsync("alpha beta-gamma delta");
            (double x, double y) = page.CellCenter("beta-gamma", 5);
            string copied = await CopiedByAsync(() => page.DoubleClickAsync(x, y), "double-click");
            Assert.AreEqual("gamma", copied);
            Assert.AreEqual("gamma", page.SelectionText(), "the word stays selected after copy");
            await AppDriver.PauseAsync(250);
            Assert.AreEqual("gamma", page.SelectionText(), "and it is still selected a moment later");

            // A Shift+drag's selection stays after it copies.
            await page.RunAsync("clear; printf 'alpha%s one\\n' ''");
            await page.WaitForAsync("alpha one");
            (double fromX, double fromY) = page.CellCenter("alpha", 0);
            (double toX, double toY) = page.CellCenter("alpha", 4);
            string dragged = await CopiedByAsync(
                () => page.ShiftDragAsync(fromX, fromY, toX + 2, toY), // past the last letter's middle
                "Shift+drag");
            Assert.AreEqual("alpha", dragged, "the Shift+drag copies");
            Assert.AreEqual("alpha", page.SelectionText(), "the Shift+drag's selection");
            await AppDriver.PauseAsync(1000); // negative window, anchored on the copy
            Assert.AreEqual("alpha", page.SelectionText(), "the selection stays after the drag copied");

            // A press that moves 4 px is a click, not a drag: it copies nothing.
            await page.RunAsync("clear; printf 'alpha%s two\\n' ''");
            await page.WaitForAsync("alpha two");
            SetClipboardText("kept-1");
            (double clickX, double clickY) = page.CellCenter("alpha", 1);
            await page.MouseAsync(Term.WmLButtonDown, clickX, clickY, 1);
            await page.MouseAsync(Term.WmMouseMove, clickX + 4, clickY, 1);
            await page.MouseAsync(Term.WmLButtonUp, clickX + 4, clickY, 0);
            await AppDriver.PauseAsync(300);
            Assert.AreEqual("kept-1", ClipboardText(), "a 4 px move is a click: nothing was copied");

            // A double-click drag extends the selection word by word.
            await page.RunAsync("clear; printf 'alpha%s beta-gamma delta\\n' ''");
            await page.WaitForAsync("alpha beta-gamma delta");
            (double dragFromX, double dragFromY) = page.CellCenter("beta-gamma", 0);
            (double dragToX, double dragToY) = page.CellCenter("delta", 2);
            string extended = await CopiedByAsync(
                () => page.DoubleClickAndDragAsync(dragFromX, dragFromY, dragToX, dragToY),
                "double-click drag");
            Assert.AreEqual("beta-gamma delta", extended, "the double-click drag copies whole words");
            Assert.AreEqual("beta-gamma delta", page.SelectionText(), "the double-click drag's selection");
        }

            // Part 3: A_card_opened_after_a_terminal_double_click_stays_open
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            await page.RunAsync("clear; printf 'alpha beta-gamma delta\\n'");
            await page.WaitForAsync("alpha beta-gamma delta");
            (double x, double y) = page.CellCenter("beta-gamma", 5);
            // The windows below are anchored on the double-click's own copy:
            // once it is on the clipboard the app has taken the double-click's
            // messages. Nothing is written to the clipboard while that copy is
            // pending (nightly 519); the class's cleanup gives the user's
            // clipboard back (vetting L-18/L-19).
            const string sentinel = "ssh-copy-sentinel";
            SetClipboardText(sentinel);
            // The second press and release are posted together: their
            // messages can still be queued when the card opens.
            await page.DoubleClickAsync(x, y, quick: true);
            await OpenForwardsCardAsync(app);
            _ = await WaitCopiedAsync(sentinel, "the double-click to copy");
            await AppDriver.PauseAsync(500); // negative window, anchored on the copy
            Assert.IsTrue(
                app.IsShown("ForwardsCard"),
                $"the card closed after a terminal double-click; last overlay close: {app.LastOverlayCloseReason()}");

            // A press made after it opened is not queued: it still light-dismisses
            // the card, as a user's click must.
            await page.ClickAsync(x, y);
            await AppDriver.WaitAsync(() => !app.IsShown("ForwardsCard"), Short, "the card to close on a press in the terminal");
            StringAssert.Contains(app.LastOverlayCloseReason(), "press in the terminal");

            // A quick double-click, its copy, then an open: the double-click's
            // messages have been taken before the card opens, and the card
            // must not need a timing window to survive the control's own pick.
            SetClipboardText(sentinel);
            await page.DoubleClickAsync(x, y, quick: true);
            _ = await WaitCopiedAsync(sentinel, "the second double-click to copy");
            await OpenForwardsCardAsync(app);
            await AppDriver.PauseAsync(500); // negative window, anchored on the copy and the open card
            Assert.IsTrue(
                app.IsShown("ForwardsCard"),
                $"the card closed after a delayed open; last overlay close: {app.LastOverlayCloseReason()}");

            // A press in the window outside the card closes it.
            var main = new IntPtr(app.Window.Current.NativeWindowHandle);
            await AppDriver.PostClickAsync(main, app.Get("TabStrip"));
            await AppDriver.WaitAsync(() => !app.IsShown("ForwardsCard"), Short, "the card to close on a window click");
            StringAssert.Contains(app.LastOverlayCloseReason(), "press in the window");
        }

            // Part 4: A_huge_paste_asks_first
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            string title = app.PillTitle(0);
            string before = page.Text();
            SetClipboardText(new string('x', 2 * 1024 * 1024));
            await AppDriver.WaitAsync(
                () => ClipboardText() is { Length: 2 * 1024 * 1024 },
                Short,
                "the 2 MiB clipboard payload before the paste");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => app.IsShown("ConfirmText")); // Ctrl+Shift+V
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the huge-paste question");
            StringAssert.StartsWith(app.Text("ConfirmText"), "paste 2.0 MB (");
            StringAssert.EndsWith(app.Text("ConfirmText"), $" into {title}?");
            await app.WaitFocusAsync("ConfirmCancelButton", "Cancel is the default");
            app.ConfirmCancel();
            await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "the question closes");
            await AppDriver.PauseAsync(300);
            Assert.AreEqual(before, page.Text(), "Cancel sends nothing");

            await page.RunAsync(
                "stty -icanon -echo min 1; echo raw-$((2+2)); timeout --foreground 30 head -c 2097152 | wc -c | sed 's/^ */got-/'; stty sane");
            await page.WaitForAsync("raw-4"); // not ready-4: ready-42 above has it, and a paste before stty loses most of itself
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => app.IsShown("ConfirmText"));
            await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the huge-paste question again");
            StringAssert.StartsWith(app.Text("ConfirmText"), "paste 2.0 MB (");
            StringAssert.EndsWith(app.Text("ConfirmText"), $" into {title}?");
            app.ConfirmYes();

            await AppDriver.WaitAsync(
                () => page.Text().Split('\n').Any(line => line.Trim().StartsWith("got-", StringComparison.Ordinal) && !line.Contains("sed", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(60),
                "the byte count");
            string got = page.Text().Split('\n')
                .Select(line => line.Trim())
                .Last(line => line.StartsWith("got-", StringComparison.Ordinal) && !line.Contains("sed", StringComparison.Ordinal));
            Assert.AreEqual("got-2097152", got);
            await page.RunAsync("echo after-$((5+5))");
            await page.WaitForAsync("after-10");
        }

            // Part 5: Cursor_blink_follows_the_windows_animation_setting
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
        // Reads the user's setting and never changes it: it is global desktop
        // state, and a killed test run must not leave it altered. Whichever
        // way it is set, the cursor must follow it; the other state is a
        // manual check in ACCEPTANCE.md.
        bool animations = SystemParameters.ClientAreaAnimation;
        Note($"Windows animation effects are {(animations ? "on" : "off")}");
            // An idle prompt: the only thing that can change between frames is
            // the cursor. A blinking cursor makes some of 6 frames over 1.5 s
            // differ; a steady one keeps them identical.
            await page.RunAsync("clear; echo blink-$((1+1))");
            await page.WaitForAsync("blink-2");
            // The marker row painted and still: from here only the cursor can
            // change, so a frame that differs is a blink, not a late paint.
            _ = await PaintedAsync(() => Shot(page, "blink-2"), [0, 1, 2, 3, 4, 5, 6], [8, 9], "the marker is painted");
            var frames = new HashSet<string>();
            for (int i = 0; i < 6; i++)
            {
                // Rows 0-2: the marker, then the prompt with the cursor.
                TerminalPixels shot = await page.CaptureAsync("blink-2", 0, 0);
                frames.Add(string.Concat(Enumerable.Range(0, 40).Select(c => shot.Cell(c, 0) + shot.Cell(c, 1) + shot.Cell(c, 2))));
                await AppDriver.PauseAsync(250);
            }

            Assert.AreEqual(animations, frames.Count > 1, $"{frames.Count} distinct frames");
        }
        }
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Keywords_are_coloured_in_the_output()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            JsonSerializer.Serialize(new
            {
                highlightKeywords = true,
                colorScheme = "campbell",
                highlightRed = "error",
                highlightYellow = string.Empty,
                highlightGreen = string.Empty,
                highlightCyan = string.Empty,
            }));
        await using AppDriver app = await StartAsync();
        _ = await app.ConnectAsync(Modern, password: Password);
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("printf 'build ERROR here errors\\n'; echo kw-$((2+2))");
        await page.WaitForAsync("kw-4");
        TerminalPixels shot = await PixelsAsync(
            () => page.CaptureAsync("build ERROR here errors", 0, 0).GetAwaiter().GetResult(),
            s => Enumerable.Range(6, 5).SelectMany(c => s.CellPixels(c, 0)).Contains("#E74856"),
            "ERROR is red");
        Assert.IsTrue(
            Enumerable.Range(6, 5).SelectMany(c => shot.CellPixels(c, 0)).Contains("#E74856"),
            "ERROR is red");
        Assert.IsFalse(
            Enumerable.Range(17, 6).SelectMany(c => shot.CellPixels(c, 0)).Contains("#E74856"),
            "errors is not");

        await app.OpenSettingsAsync();
        Toggle(app, "HighlightCheck");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closed");
        TerminalPixels off = await PixelsAsync(
            () => page.CaptureAsync("build ERROR here errors", 0, 0).GetAwaiter().GetResult(),
            s => !Enumerable.Range(6, 5).SelectMany(c => s.CellPixels(c, 0)).Contains("#E74856"),
            "off takes the colour away at once");
        Assert.IsFalse(
            Enumerable.Range(6, 5).SelectMany(c => off.CellPixels(c, 0)).Contains("#E74856"),
            "off takes the colour away at once");
    }

    /// <summary>
    /// The capture shows the cleared prompt, not a stale frame: cell 6 is the
    /// painted <c>&gt;</c>, cell 7 is its blank space, and cell 8 is the
    /// cursor. An old prompt's glyph at 7 or at 8 fails this, so the wait
    /// keeps capturing until the renderer catches up (the build VM raced the
    /// clear, 2026-12-03).
    /// </summary>
    /// <summary>The pixels of the prompt's row (cells 0–8: <c>PROMPT&gt;</c> and the cursor).</summary>
    private static string PromptRow(TerminalPixels shot) =>
        string.Join('|', Enumerable.Range(0, 9).Select(column => string.Join(',', shot.CellPixels(column, 0))));

    private static bool PromptPainted(TerminalPixels shot)
    {
        int width = (int)Math.Round(shot.CellWidth);
        if (width < 1)
        {
            return false;
        }

        string[] space = [.. shot.CellPixels(7, 0)];
        int middle = (((space.Length / width) / 2) * width) + (width / 2);
        return middle < space.Length &&
               space[middle] == "#000000" &&
               shot.CellPixels(6, 0).Any(pixel => pixel != "#000000") &&
               shot.CellPixels(8, 0).Distinct().Count() > 1;
    }

    /// <summary>One cell's pixels and its pixel width, for the cursor assertions.</summary>
    private static (string[] Pixels, int Width) CursorCell(TerminalPixels shot, int column) =>
        ([.. shot.CellPixels(column, 0)], (int)Math.Round(shot.CellWidth));

    private static AutomationElement InCard(AutomationElement card, string automationId) =>
        card.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
        ?? throw new InvalidOperationException($"{automationId} is not in the settings card");

    private static void SelectComboItem(AutomationElement combo, string name)
    {
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement item = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
            ?? throw new InvalidOperationException($"{name} is not in the combo");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    /// <summary>
    /// A steady bar: a full-height pixel column in the cell's left quarter is
    /// the cursor colour, and the cell's middle column is not. The column is
    /// searched for, not assumed to be the first: the cell's pixel bounds are
    /// rounded, so at some scalings the bar starts one pixel in (the build VM,
    /// 2026-12-03).
    /// </summary>
    /// <summary>The first full-height, non-background column in the cell's left quarter, or -1.</summary>
    private static int BarColumn(string[] pixels, int width)
    {
        int rows = pixels.Length / width;
        for (int x = 0; x <= width / 4; x++)
        {
            string top = pixels[x];
            if (top != "#000000" && Enumerable.Range(0, rows).All(y => pixels[(y * width) + x] == top))
            {
                return x;
            }
        }

        return -1;
    }

    private static void AssertBarCursor(string[] pixels, int width, string context)
    {
        int rows = pixels.Length / width;
        int column = BarColumn(pixels, width);
        Assert.IsTrue(column >= 0, $"a bar cursor is a thin line at the left of its cell: no full-height column in the left quarter of {width}×{rows}:\n{CellMap(pixels, width)}\n{context}");
        for (int y = 0; y < rows; y++)
        {
            Assert.AreEqual("#000000", pixels[(y * width) + (width / 2)], "the middle of the cell is not the cursor");
        }
    }

    /// <summary>The cell as rows of <c>.</c> (background) and <c>#</c>, for a failure message.</summary>
    private static string CellMap(string[] pixels, int width) =>
        string.Join('\n', Enumerable.Range(0, pixels.Length / width)
            .Select(y => new string([.. Enumerable.Range(0, width).Select(x => pixels[(y * width) + x] == "#000000" ? '.' : '#')])));

    /// <summary>
    /// A line across the whole cell in its bottom quarter, with the middle
    /// row background. The whole line counts: the <c>c</c> of the typed
    /// <c>clear</c> also has an empty middle and a painted bottom (the build
    /// VM, 2026-12-03).
    /// </summary>
    private static bool HasUnderline(string[] pixels, int width)
    {
        int rows = pixels.Length / width;
        int middle = rows / 2;
        if (pixels[(middle * width) + (width / 2)] != "#000000")
        {
            return false;
        }

        for (int bottom = rows - 1; bottom >= (rows * 3) / 4; bottom--)
        {
            string cursor = pixels[(bottom * width) + (width / 2)];
            if (cursor != "#000000")
            {
                return Enumerable.Range(0, width).All(x => pixels[(bottom * width) + x] == cursor);
            }
        }

        return false;
    }

    /// <summary>A steady underline: a cursor row in the cell's bottom quarter, the middle row is not.</summary>
    private static void AssertUnderlineCursor(string[] pixels, int width, string context)
    {
        int rows = pixels.Length / width;
        int middle = rows / 2;
        Assert.AreEqual("#000000", pixels[(middle * width) + (width / 2)], "the middle of the cell is not the cursor");
        int bottom = rows - 1;
        while (bottom > middle && pixels[(bottom * width) + (width / 2)] == "#000000")
        {
            bottom--;
        }

        Assert.IsTrue(bottom >= (rows * 3) / 4, $"an underline cursor is a line at the bottom of its cell\n{context}");
        string cursor = pixels[(bottom * width) + (width / 2)];
        Assert.AreNotEqual("#000000", cursor, "an underline cursor is a line at the bottom of its cell");
        for (int x = 0; x < width; x++)
        {
            Assert.AreEqual(cursor, pixels[(bottom * width) + x], $"the underline's row:\n{CellMap(pixels, width)}\n{context}");
        }
    }

    [TestMethod]
    [TestCategory("Release")]
    public async Task Connected_tab_programs_paste_and_close()
    {
        // Part 1: Programs_keys_paste_and_wide_characters
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            {
            // The fixture's /tmp and tmux sockets are shared by every run; this
            // test's own names cannot collide with another run's (vetting L-16).
            // Three characters: tmux truncates its status line, and the check
            // below waits for the socket's name in it.
            string suffix = Guid.NewGuid().ToString("N")[..3];
            string textPath = $"/tmp/acc-{suffix}.txt";
            string bigPath = $"/tmp/big-{suffix}.txt";
            string socket = $"acc-{suffix}";
            try
            {
                await page.RunAsync("echo \"$TERM $COLORTERM\"");
                await page.WaitForAsync("xterm-256color truecolor");

                // vim: Esc must reach it, or ':wq' would be typed into the file.
                await page.RunAsync($"rm -f {textPath}; vim -u NONE {textPath}");
                // vim draws its ~ lines before it has finished asking the terminal
                // its questions; keys typed then can be taken as the answers. Its
                // "[New File]" message comes once it is ready for typing.
                await page.WaitForAsync("[New File]");
                await page.TypeAsync("ihello-vim");
                await page.EscapeAsync();
                await page.RunAsync(":wq");
                await page.RunAsync($"cat {textPath}; echo vim-$((2+3))");
                await page.WaitForAsync("vim-5");
                Assert.IsTrue(await page.ContainsAsync("\nhello-vim"), "vim saved what was typed: Esc reached it");

                // less on a large file, to the end and out again.
                await page.RunAsync($"seq 1 $((100000*2)) > {bigPath}; less {bigPath}");
                await page.WaitForAsync("\n20\n");
                await page.TypeAsync("G");
                await page.WaitForAsync("200000");
                await page.TypeAsync("q");
                await page.RunAsync("echo less-$((5+5))");
                await page.WaitForAsync("less-10");

                await page.RunAsync("htop");
                await page.WaitForAsync("Load average");
                await page.TypeAsync("q");
                await page.RunAsync("echo htop-$((6+6))");
                await page.WaitForAsync("htop-12");

                await page.RunAsync($"tmux -L {socket} kill-server 2>/dev/null; tmux -L {socket} new -s {socket}");
                await page.WaitForAsync($"[{socket}]");
                await page.RunAsync($"tmux -L {socket} kill-server");
                // The probe reads the active buffer: tmux's status line lives on the
                // alternate screen, so it disappears as soon as tmux has exited.
                var tmuxGone = Stopwatch.StartNew();
                while (await page.ContainsAsync($"[{socket}]"))
                {
                    Assert.IsTrue(tmuxGone.Elapsed < Short, "tmux did not exit");
                    await AppDriver.PauseAsync(100);
                }

                Note($"tmux gone after {tmuxGone.ElapsedMilliseconds} ms");
                await page.RunAsync("echo tmux-$((7+1))");
                await page.WaitForAsync("tmux-8");

                // Ctrl+C interrupts.
                await page.RunAsync("sleep 30");
                await AppDriver.PauseAsync(300);
                var watch = Stopwatch.StartNew();
                await page.CtrlAsync('c');
                await page.RunAsync("echo intr-$((7+7))");
                await page.WaitForAsync("intr-14", TimeSpan.FromSeconds(5));
                Note($"Ctrl+C on sleep → prompt: {watch.ElapsedMilliseconds} ms");

                // Bracketed paste (Shift+right-click, through the paste box): nothing runs until Enter.
                DataObject? clipboard = SnapshotClipboard();
                try
                {
                    SetClipboardText("echo p-$((8+8))\necho q-$((9+9))");
                    (double px, double py) = page.CellCenter("intr-14", 0);
                    await page.RightClickAsync(px, py, shift: true);
                    await PasteBoxAsync(app);
                    AppDriver.Click(app.Find("PasteBoxPaste")!);
                    await page.WaitForAsync("echo p-");

                    // A negative check: the pasted text is shown before a wrongly
                    // executed line would print its output, so give it time to.
                    await AppDriver.PauseAsync(700);
                }
                finally
                {
                    RestoreClipboard(clipboard);
                }
                Assert.IsFalse(await page.ContainsAsync("p-16"), "a pasted newline must not execute");
                await page.EnterAsync();
                await page.WaitForAsync("q-18");
                Assert.IsTrue(await page.ContainsAsync("p-16"));

                // The server may set the clipboard (OSC 52) by default, as in Windows
                // Terminal; with the setting off it is blocked and the status says so.
                DataObject? beforeOsc = SnapshotClipboard();
                try
                {
                    SetClipboardText("before-osc");
                    await page.RunAsync("printf '\\033]52;c;b3NjNTItcHJvYmUtb2s=\\a'; echo sent-$((20+3))");
                    await page.WaitForAsync("sent-23");
                    await AppDriver.WaitAsync(() => ClipboardText() == "osc52-probe-ok", Short, "by default the server's OSC 52 sets the clipboard");
                    Assert.IsFalse(
                        app.Text("StatusLine").Contains("clipboard write blocked", StringComparison.Ordinal),
                        "nothing is blocked by default");

                    await app.OpenSettingsAsync();
                    Toggle(app, "ServerSetsClipboardCheck");
                    app.Invoke("OkSettingsButton");
                    await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
                    await page.ClickAsync(5, 2);
                    SetClipboardText("before-osc");
                    await page.RunAsync("printf '\\033]52;c;b3NjNTItcHJvYmUtb2s=\\a'; echo sent-$((30+3))");
                    await page.WaitForAsync("sent-33");
                    // The status is the app saying it handled and refused the
                    // sequence: waiting for it anchors the negative check and
                    // makes the pause unnecessary (vetting L-4).
                    await AppDriver.WaitAsync(
                        () => app.Text("StatusLine").Contains("clipboard write blocked", StringComparison.Ordinal),
                        Short,
                        "the block is said in the status");
                    Assert.AreEqual("before-osc", ClipboardText(), "with the setting off the server's OSC 52 does not reach the clipboard");
                    Assert.IsTrue(
                        page.Text().Split('\n').Any(line => line.Trim() == "sent-33"),
                        "the cancelled sequence leaves nothing on the screen before the next output");
                }
                finally
                {
                    RestoreClipboard(beforeOsc);
                }

                // Wide characters take two cells. Ask the terminal where the cursor
                // ended up (DSR 6): after W, :, A, two cells for the emoji, B, two
                // for the CJK character and C, it must be on column 10.
                // The word is split in the command ("co""l-"), so only the answer,
                // not the echoed command line, can satisfy the wait (full gate 492
                // read the screen before the answer had come).
                await page.RunAsync("printf '\\rW%s:A\\U0001F642B\\u6F22C\\e[6n' ''; read -s -d R pos; echo \" co\"\"l-${pos##*;}\"");
                await page.WaitForAsync(" col-");
                StringAssert.Contains(page.Text(), " col-10", "the emoji and the CJK character take two cells each");

                // Resize: the remote sees the new grid.
                (int beforeColumns, int beforeRows) = Grid(app);
                app.Resize(1000, 640);
                await AppDriver.WaitAsync(() => Grid(app) != (beforeColumns, beforeRows), Short, "the grid to follow the window");
                (int cols, int rows) = Grid(app);
                await page.RunAsync("echo size-$(stty size | tr ' ' x)");
                await page.WaitForAsync($"size-{rows}x{cols}");
                StringAssert.EndsWith(app.Get("StatusLine").Current.HelpText, $" · {cols}×{rows}");

                // exit closes the tab cleanly and keeps the scrollback.
                await page.RunAsync("exit");
                await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnected");
                Assert.AreEqual("disconnected · connection closed · press r to reconnect", app.Text("StatusLine"));
                StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "closed");
                Assert.IsTrue(await page.ContainsAsync("intr-14"), "the scrollback stays readable");
                await page.WaitForAsync("[connection closed · press r to reconnect]"); // the terminal says how to come back
            }
            finally
            {
                // On the fixture itself, not typed into the tab: the shell has
                // exited on a pass, and on a failure it may be in vim or less.
                // The files and the tmux server are sshtest's (/tmp is sticky),
                // hence sudo (vetting V12-7). A cleanup that fails is a note: it
                // must not hide the test's own result.
                try
                {
                    string left = await FixtureHost.RunBashAsync(
                        $"sudo -n rm -f {textPath} {bigPath}; sudo -n -u sshtest tmux -L {socket} kill-server 2>/dev/null; true");
                    if (left.Length > 0)
                    {
                        Note($"the fixture cleanup said: {left}");
                    }
                }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Note($"the fixture cleanup of {textPath}, {bigPath} and tmux {socket} failed: {ex.Message}");
                }
            }
            }

            // Part 2: Copy_and_paste_work_like_securecrt
        {
            await app.ClosePillAsync(0);
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            DataObject? original = SnapshotClipboard();
            try
            {
                await page.RunAsync("clear; printf 'alpha%s beta-gamma pi5.lan delta\\n' ''");
                await page.WaitForAsync("alpha beta-gamma pi5.lan delta");

                // Copy at once: Shift+click and Shift+double-click take the word,
                // split at SecureCRT's delimiters; Shift+drag the range.
                (double bx, double by) = page.CellCenter("beta-gamma", 1);
                Assert.AreEqual("beta", await CopiedByAsync(
                    async () =>
                    {
                        await page.MouseAsync(Term.WmLButtonDown, bx, by, 1 | 4);
                        await page.MouseAsync(Term.WmLButtonUp, bx, by, 4);
                    },
                    "Shift+click"));
                (double dx, double dy) = page.CellCenter("delta", 2);
                // Quick: its release is in the queue while the word is being picked,
                // and must still be the one swallowed, not the drag's below.
                Assert.AreEqual("delta", await CopiedByAsync(() => page.DoubleClickAsync(dx, dy, shift: true, quick: true), "Shift+double-click"));
                (double fromX, double fromY) = page.CellCenter("alpha", 0);
                (double toX, double toY) = page.CellCenter("beta-gamma", 9); // the last letter: past its middle it is selected
                Assert.AreEqual("alpha beta-gamma", await CopiedByAsync(() => page.ShiftDragAsync(fromX, fromY, toX + 2, toY), "Shift+drag"));

                // The drag left its selection on screen. The first right press
                // confirms the copy by clearing the marker and pastes nothing;
                // the next right press pastes.
                Assert.AreEqual("alpha beta-gamma", page.SelectionText().Trim(), "the drag's selection");
                (double rx, double ry) = page.CellCenter("delta", 0);
                SetClipboardText("echo r-$((5+5))");
                await page.RightClickAsync(rx, ry, shift: true);
                await AppDriver.WaitAsync(() => page.SelectionText().Length == 0, Short, "the first Shift+right-click clears the selection");
                await AppDriver.PauseAsync(500);
                Assert.IsFalse(await page.ContainsAsync("echo r-"), "the clearing press does not paste");
                Assert.AreEqual("alpha beta-gamma", ClipboardText()?.Trim(), "the press confirmed the marked text's copy");

                // A plain right-click pastes by default.
                SetClipboardText("echo r-$((5+5))");
                await page.RightClickAsync(rx, ry);
                await page.EnterAsync();
                await page.WaitForAsync("r-10");

                // Turned off, a plain right-click does not paste.
                await app.OpenSettingsAsync();
                await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
                Toggle(app, "RightClickPastesCheck");
                app.Invoke("ApplySettingsButton");
                await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "right-click paste off");
                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("RightClickPastesCheck"), Short, "back to the tab");
                SetClipboardText("echo w-$((7+8))");
                await page.RightClickAsync(rx, ry);
                await AppDriver.PauseAsync(500);
                Assert.IsFalse(await page.ContainsAsync("echo w-"), "with the setting off, a plain right-click does not paste");

                // Shift+right-click still pastes, one line at once.
                SetClipboardText("echo q-$((2+3))");
                await page.RightClickAsync(rx, ry, shift: true);
                await page.EnterAsync();
                await page.WaitForAsync("q-5");
                CollectionAssert.Contains(page.Text().Split('\n'), "q-5", "pasted once, by the Shift+right-click");

                // More than one line: the paste box, edited, then Paste. Bracketed,
                // so nothing runs until Enter.
                SetClipboardText("echo m-$((1+1))\necho n-$((2+2))");
                await page.RightClickAsync(rx, ry, shift: true);
                AutomationElement box = await PasteBoxAsync(app);
                StringAssert.StartsWith(app.Find("PasteBoxTitle")!.Current.Name, "paste 2 lines");
                var value = (ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern);
                Assert.AreEqual("echo m-$((1+1))\necho n-$((2+2))", value.Current.Value.ReplaceLineEndings("\n"));
                value.SetValue("echo m-$((1+1))\r\necho n-$((3+3))");
                AppDriver.Click(app.Find("PasteBoxPaste")!);
                await AppDriver.WaitAsync(() => app.Find("PasteBoxText") is null, Short, "the box closes");
                await page.WaitForAsync("echo m-");

                // A negative check: give a wrongly executed line time to print.
                await AppDriver.PauseAsync(500);
                Assert.IsFalse(await page.ContainsAsync("n-6"), "a pasted line break must not execute");
                await page.EnterAsync();
                await page.WaitForAsync("n-6");
                Assert.IsTrue(await page.ContainsAsync("m-2"));

                // Cancel sends nothing.
                SetClipboardText("echo c-$((4+4))\necho d-$((5+5))");
                await page.RightClickAsync(rx, ry, shift: true);
                _ = await PasteBoxAsync(app);
                AppDriver.Click(app.Find("PasteBoxCancel")!);
                await AppDriver.WaitAsync(() => app.Find("PasteBoxText") is null, Short, "Cancel closes the box");
                await page.RunAsync("echo after-$((2*3))");
                await page.WaitForAsync("after-6");
                Assert.IsFalse(await page.ContainsAsync("c-8"), "Cancel pastes nothing");

                // All three are settings: only a space as delimiter, a plain
                // right-click that pastes, and multi-line pastes sent straight.
                await app.OpenSettingsAsync();
                await AppDriver.WaitAsync(() => app.IsShown("WordDelimitersField"), Short, "the settings card");
                app.SetValue("WordDelimitersField", " ");
                Toggle(app, "RightClickPastesCheck");
                Toggle(app, "EditMultiLinePasteCheck");
                app.Invoke("ApplySettingsButton");
                await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
                using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
                {
                    Assert.AreEqual(" ", document.RootElement.GetProperty("wordDelimiters").GetString());
                    Assert.IsTrue(document.RootElement.GetProperty("rightClickPastes").GetBoolean());
                    Assert.IsFalse(document.RootElement.GetProperty("editMultiLinePaste").GetBoolean());
                }

                await app.EscapeAsync();
                await AppDriver.WaitAsync(() => !app.IsShown("WordDelimitersField"), Short, "back to the tab");
                await page.RunAsync("clear; printf 'host%s pi5.lan:22/x-y end\\n' ''");
                await page.WaitForAsync("host pi5.lan:22/x-y end");
                (double px, double py) = page.CellCenter("pi5.lan", 2);
                Assert.AreEqual("pi5.lan:22/x-y", await CopiedByAsync(() => page.DoubleClickAsync(px, py), "double-click"));

                (double ex, double ey) = page.CellCenter("end", 0);
                Assert.AreEqual("pi5.lan:22/x-y", page.SelectionText().Trim(), "the double-click's selection");
                await page.RightClickAsync(ex, ey);
                await AppDriver.WaitAsync(() => page.SelectionText().Length == 0, Short, "the first plain right-click clears the selection");
                await AppDriver.PauseAsync(700);
                Assert.AreEqual("pi5.lan:22/x-y", ClipboardText()?.Trim(), "the clearing press re-copied the selection");
                Assert.IsNull(app.Find("PasteBoxText"), "the clearing press opens no box");

                // The plain right-click that pastes: nothing is selected now.
                SetClipboardText("echo s-$((6+6))\necho t-$((7+7))");
                await page.RightClickAsync(ex, ey);
                // The pasted line is the positive signal; the box and the
                // "not executed" checks follow it (vetting L-9).
                await page.WaitForAsync("echo s-");
                // Negative window, anchored on the pasted echo: a second line
                // run wrongly would print t-14 after it (vetting L-9).
                await AppDriver.PauseAsync(500);
                Assert.IsNull(app.Find("PasteBoxText"), "no box, the setting sends it straight");
                Assert.IsTrue(await page.ContainsAsync("echo s-"), "the paste reached the terminal");
                Assert.IsFalse(await page.ContainsAsync("t-14"), "still bracketed");
                await page.EnterAsync();
                await page.WaitForAsync("t-14");
            }
            finally
            {
                RestoreClipboard(original);
            }
        }

            // Part 3: Connected_tab_is_all_terminal_and_tab_completes
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            // Console first: no connect row or message line above the terminal.
            Assert.IsFalse(app.IsShown("TargetField"), "connect row");
            Assert.IsFalse(app.IsShown("MessageLine"), "message line");
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            Rect window = app.Window.Current.BoundingRectangle;
            Rect card = AutomationElement.FromHandle(page.Hwnd).Current.BoundingRectangle;
            double gap = (card.Top - window.Top) / scale;
            Note($"terminal starts {gap:0} DIP below the window top (header 48)");
            Assert.IsTrue(gap <= 48 + 16, $"the terminal starts right under the header, not {gap:0} DIP down");
            double side = (card.Left - window.Left) / scale;
            Assert.IsTrue(side is >= 6 and <= 8, $"the border is thin, and the window's edge can still be grabbed: {side:0.#} DIP");

            // Nothing on a connected tab takes the keyboard, so a Tab key press
            // is the shell's: bash completes `ech`, and the focus stays put.
            await page.TypeAsync("ech");
            await page.TabAsync();
            await AppDriver.PauseAsync(300); // negative window: Tab must not move the focus out in this time
            AutomationElement focused = AutomationElement.FocusedElement;
            Assert.AreEqual(page.Hwnd, app.FocusedHwnd(),
                $"Tab moved the focus out of the terminal, to {focused.Current.ControlType.ProgrammaticName} '{focused.Current.Name}' ({focused.Current.AutomationId})");
            await page.TypeAsync(" tab-$((6*7))");
            await page.EnterAsync();
            await page.WaitForAsync("tab-42");

            await ArrowKeysReachTheShellAsync(app, page);

            // Duplicate tab connects a second tab like the first; the copy
            // reuses the typed password from memory and does not ask.
            await app.OpenContextMenuAsync(app.Pills()[0]);
            AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate Tab", Short);
            AppDriver.Click(duplicate);
            await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "the duplicated tab");
            Term copy = await app.ActiveTerminalAfterAsync(page.Hwnd); // the copy's own, not the first tab's (vetting L-12)
            await AppDriver.PauseAsync(500); // negative window: the copy must not ask
            Assert.IsFalse(copy.Text().Contains("Password:", StringComparison.Ordinal), "the duplicated tab does not ask");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the duplicated tab connects");
            await copy.RunAsync("echo copy-$((1+1))");
            await copy.WaitForAsync("copy-2");

            // Only the active pill has a close button (PLAN.md 7: the others
            // stay narrow); a connected tab asks first.
            AutomationElement[] closers = app.CloseTabButtons();
            Assert.AreEqual(1, closers.Length, "only the active tab shows its ×");
            Rect copyPill = app.Pills()[1].Current.BoundingRectangle;
            Rect closer = closers[0].Current.BoundingRectangle;
            Assert.IsTrue(copyPill.Contains(new Point(closer.Left + (closer.Width / 2), closer.Top + (closer.Height / 2))), $"the × is the active copy's: {closer} in {copyPill}");
            string copyTitle = app.PillTitle(1);
            AppDriver.Click(closers[0]);
            Assert.AreEqual($"close {copyTitle}?", await app.WaitConfirmAsync());
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.Pills().Length == 1, Short, "the closed tab");

            // + opens the dialog; no unconnected tab is made.
            app.Invoke("NewTabButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the new-connection dialog");
            app.Invoke("CancelDialogButton");
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
            Assert.AreEqual(1, app.Pills().Length, "no tab was added");
            Assert.IsFalse(app.IsShown("ConfirmCancelButton"), "no header question either");

            // Closing the window asks in the header with the count; Cancel keeps it.
            app.Close();
            Assert.AreEqual("1 session open · close it?", await app.WaitConfirmAsync());
            // The managed UIAutomationClient on this .NET throws for property
            // 30135 (see MAINTENANCE-2-RESULT.md); the XAML sets Polite and the
            // manual NVDA item covers it. The accessible text is still asserted.
            StringAssert.Contains(app.Get("ConfirmText").Current.HelpText, "close", "the question is readable");
            AssertQuestionHangsUnderTheCaptionButtons(app);
            app.ConfirmCancel();
            await AppDriver.PauseAsync(300);
            Assert.IsFalse(app.HasExited);
            app.Close();
            _ = await app.WaitConfirmAsync();
            app.ConfirmYes();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
        }
        }
    }

    [TestMethod]
    [TestCategory("Release")]
    public async Task Connected_tab_clicks_and_double_clicks()
    {
        // Part 1: Clicking_a_tab_shows_its_terminal
        (AppDriver app, Term first) = await ConnectedAsync();
        await using (app)
        {
            {
            await first.RunAsync("echo tab-one");
            await first.WaitForAsync("tab-one");

            app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            Term second = await app.ActiveTerminalAsync();
            Assert.AreNotEqual(first.Hwnd, second.Hwnd);

            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first pill is selected");
            Term shown = await app.ActiveTerminalAsync();
            Assert.AreEqual(first.Hwnd, shown.Hwnd, "the first tab's terminal");
            StringAssert.Contains(shown.Text(), "tab-one");

            AppDriver.Click(app.Pills()[1]);
            await AppDriver.WaitAsync(() => app.Pills()[1].Current.ItemStatus == "on", Short, "the second pill is selected");
            Assert.AreEqual(second.Hwnd, (await app.ActiveTerminalAsync()).Hwnd, "the second tab's terminal");
            }

            // Part 2: Mouse_reporting_double_click_goes_to_the_program_and_shift_selects
        {
            { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            Term page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            await page.RunAsync("clear; printf 'alpha beta-gamma delta\\n'; printf '\\e[?1000h\\e[?1006h'; cat -v");
            await page.WaitForAsync("alpha beta-gamma delta");
            await AppDriver.PauseAsync(300);
            (double x, double y) = page.CellCenter("alpha beta-gamma delta", 13);
            SetClipboardText("kept-2");
            int before = Occurrences(page.Text(), "^[[<0;");

            await page.DoubleClickAsync(x, y);
            await AppDriver.WaitAsync(
                () => Occurrences(page.Text(), "^[[<0;") == before + 4,
                Short,
                "the program received both presses and releases");
            Assert.AreEqual("kept-2", ClipboardText(), "a plain double-click does not copy");
            Assert.AreEqual(string.Empty, page.SelectionText(), "a plain double-click does not select");

            await app.HoldModifiersAsync(
                () => page.DoubleClickNow(x, y, shift: true),
                until: () => ClipboardText() == "gamma",
                shift: true);
            await AppDriver.WaitAsync(() => ClipboardText() == "gamma", Short, "Shift+double-click copies gamma");
            Assert.AreEqual("gamma", page.SelectionText());
            Assert.AreEqual(before + 4, Occurrences(page.Text(), "^[[<0;"), "the selection was not reported to the program");
            Assert.IsTrue(app.ModifiersClear(), "the held Shift was released");

            await page.CtrlAsync('c');
            await page.RunAsync("printf '\\e[?1000l\\e[?1006l'; echo mouse-$((4+4))");
            await page.WaitForAsync("mouse-8");
        }

            // Part 3: Double_click_and_shift_gestures_copy_the_selection
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            Term page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            // The test writes the real clipboard: keep all of it, not just text.
            DataObject? original = SnapshotClipboard();
            try
            {
                // Typed commands never contain their marker (printf '%s'), or a
                // wait could end on the echo of the typing, before the output.
                await page.RunAsync("clear; printf 'Copy%sWord other\\n' ''");
                await page.WaitForAsync("CopyWord");
                (double x, double y) = await CellAsync(page, "CopyWord", 3);
                Assert.AreEqual("CopyWord", await CopiedByAsync(() => page.DoubleClickAsync(x, y), "double-click"));

                // (Shift gestures, delimiters and pasting:
                // Connected_tab_programs_paste_and_close.)

                // A program that asked for the mouse (SGR, 1006) gets a plain
                // click as a report: press and release on the cell clicked.
                // The tty echoes it, so the screen shows ^[[<0;7;1M^[[<0;7;1m.
                // Shift+double-click selection while reporting is on is
                // covered by Mouse_reporting_double_click_goes_to_the_program_
                // and_shift_selects with HoldModifiersAsync.
                await page.RunAsync("clear; printf 'click%s here\\n' ''; printf '\\e[?1000h\\e[?1006h'; cat -v");
                await page.WaitForAsync("click here");
                await AppDriver.PauseAsync(300);
                (double cx, double cy) = await CellAsync(page, "click here", 6);
                await page.MouseAsync(Term.WmLButtonDown, cx, cy, 1);
                await page.MouseAsync(Term.WmLButtonUp, cx, cy, 0);
                await page.WaitForAsync("^[[<0;7;1M^[[<0;7;1m");
                await page.CtrlAsync('c');
                await page.RunAsync("printf '\\e[?1000l\\e[?1006l'; echo mouse-$((3+3))");
                await page.WaitForAsync("mouse-6");
            }
            finally
            {
                RestoreClipboard(original);
            }
        }
        }
    }

    [TestMethod]
    public async Task The_click_drift_setting_decides_when_a_move_is_a_drag()
    {
        string pressTrace = Path.Combine(_directory, "press-trace.txt");
        string clipboardTrace = Path.Combine(_directory, "clipboard-trace.txt");
        (AppDriver app, Term page) = await ConnectedAsync(new Dictionary<string, string>
        {
            ["SSH_PRESS_TRACE"] = pressTrace,
            ["SSH_CLIPBOARD_TRACE"] = clipboardTrace,
        });
        await using (app)
        {
            // A delimiter setting applied while a tab is open reaches it.
            await page.RunAsync("clear; printf 'alpha beta-gamma delta\\n'");
            await page.WaitForAsync("alpha beta-gamma delta");
            await app.OpenSettingsAsync();
            app.SetValue("WordDelimitersField", AppSettings.DefaultWordDelimiters.Replace("-", string.Empty, StringComparison.Ordinal));
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the delimiter setting");
            await app.EscapeAsync();

            (double dx, double dy) = page.CellCenter("beta-gamma", 5);
            string withDash = await CopiedByAsync(() => page.DoubleClickAsync(dx, dy), "double-click");
            Assert.AreEqual("beta-gamma", withDash, "an open tab gets the new delimiters");

            await app.OpenSettingsAsync();
            app.SetValue("WordDelimitersField", AppSettings.DefaultWordDelimiters);
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the delimiters restored");
            await app.EscapeAsync();

            await page.RunAsync("clear; printf 'alpha%s three\\n' ''");
            await page.WaitForAsync("alpha three");
            (double x, double y) = page.CellCenter("alpha", 1);

            async Task DragAsync(double toX)
            {
                await page.MouseAsync(Term.WmLButtonDown, x, y, 1);
                await page.MouseAsync(Term.WmMouseMove, toX, y, 1);
                await page.MouseAsync(Term.WmLButtonUp, toX, y, 0);
            }

            async Task WaitGestureAsync(int beforeGestures, int beforeCopies, string what)
            {
                await AppDriver.WaitAsync(
                    () => TraceCount(pressTrace, "gesture mouse-up") > beforeGestures,
                    Short,
                    what);
                if (LastTraceLine(pressTrace, "gesture mouse-up").Contains("copy=True", StringComparison.Ordinal))
                {
                    await AppDriver.WaitAsync(
                        () => TraceCount(pressTrace, "gesture copy-done") > beforeCopies,
                        Short,
                        what + " to copy");
                }
            }

            // Default 5 px: a 20 px move is a drag and copies.
            string copied = await CopiedByAsync(() => DragAsync(x + 20), "a 20 px drag");
            Assert.IsFalse(string.IsNullOrEmpty(copied), "a 20 px move is a drag at the default");

            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("ClickDriftField"), Short, "the settings card");
            app.SetValue("ClickDriftField", "40");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the click drift setting");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
            {
                Assert.AreEqual(40, document.RootElement.GetProperty("clickDriftPixels").GetInt32());
            }

            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("ClickDriftField"), Short, "back to the tab");

            // A real drag at 40 px sets the last gesture to a drag. The 20 px
            // press that follows at once is still a click; it must not be
            // counted as a double-click with the drag's press.
            SetClipboardText("kept-drift");
            int gestures = TraceCount(pressTrace, "gesture mouse-up");
            int copies = TraceCount(pressTrace, "gesture copy-done");
            await DragAsync(x + 60);
            await WaitGestureAsync(gestures, copies, "the 60 px drag");
            Assert.IsTrue(
                TraceCount(pressTrace, "gesture copy-done") > copies,
                "the 60 px drag copied");

            SetClipboardText("kept-drift");
            gestures = TraceCount(pressTrace, "gesture mouse-up");
            copies = TraceCount(pressTrace, "gesture copy-done");
            await DragAsync(x + 20);
            await WaitGestureAsync(gestures, copies, "the 20 px press");

            Assert.AreEqual(
                "kept-drift",
                ClipboardText(),
                $"press trace:\n{TraceText(pressTrace)}\nclipboard trace:\n{TraceText(clipboardTrace)}");
            StringAssert.Contains(
                LastTraceLine(pressTrace, "gesture mouse-up"),
                "copy=False clicks=1 drift=40 distance=20",
                "the 20 px press was a click, so it did not copy");
            Assert.AreEqual(
                copies,
                TraceCount(pressTrace, "gesture copy-done"),
                $"the 20 px press copied nothing; clipboard trace:\n{TraceText(clipboardTrace)}");
        }
    }

    /// <summary>Runs a gesture and returns what it put on the clipboard.</summary>
    private static async Task<string> CopiedByAsync(Func<Task> gesture, string what)
    {
        const string sentinel = "ssh-copy-sentinel";
        SetClipboardText(sentinel);
        await gesture();
        string copied = await WaitCopiedAsync(sentinel, what + " to copy");
        return copied.Trim();
    }

    private static Task<(double X, double Y)> CellAsync(Term page, string needle, int offset) =>
        Task.FromResult(page.CellCenter(needle, offset));

    [TestMethod]
    public async Task A_chord_reaches_the_app_without_os_input()
    {
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the dialog at start");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");
        Assert.IsTrue(app.IsShown("EmptyState"), "the empty state");

        // Ctrl+Shift+T opens the dialog from the empty state.
        await app.ChordAsync(0x54, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.Find("ConnectDialog") is not null, "the chord opened the dialog");
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, Short, "the dialog closed");

        // Shift+Tab, the drawer's key by default, toggles the drawer: an app key
        // handled through the attached-thread key state, no OS input.
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SessionDrawer"), "the chord opened the drawer");
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => !app.IsShown("SessionDrawer"), "the chord closed the drawer");

        // A connected tab: Ctrl+Shift+W asks under its pill, naming it; Cancel keeps it.
        app.Invoke("EmptyNewConnection");
        await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        string title = app.PillTitle(0);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("ConfirmText"), "the chord asked to close the tab");
        Assert.AreEqual($"close {title}?", app.Text("ConfirmText"), "the close question");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the tab");

        // Ctrl+Shift+D duplicates the active tab.
        await app.ChordAsync(0x44, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.Pills().Length == 2, "the chord duplicated the tab");
        await AppDriver.WaitAsync(() => app.PillTitle(1) == title, Short, "the copy has the tab's title");

        // From a connected terminal Shift+Tab is the drawer's too, not the shell's CSI Z.
        Term term = await app.ActiveTerminalAsync();
        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SessionDrawer"), "Shift+Tab from the terminal opened the drawer");
        await app.TypeIntoFocusAsync("zz", enter: false);
        await AppDriver.WaitAsync(() => app.Value("DrawerFilter") == "zz", Short, "the drawer's filter has the keyboard, not the terminal");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("SessionDrawer"), Short, "Escape closes a drawer that Shift+Tab opened from the terminal");
        Assert.IsFalse(app.HasExited, "and only the drawer");
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SessionDrawer"), "Shift+Tab from the terminal opened the drawer again");
        await app.ChordAsync(0x09, shift: true);
        await WaitChordAsync(app, () => !app.IsShown("SessionDrawer"), "Shift+Tab closed it again");

        // Settings → Keyboard: a field takes the next key pressed in it, and a
        // changed row is marked with its way back.
        await app.OpenSettingsAsync();
        Assert.AreEqual("Shift+Tab", app.Value("Key_sessions"), "the sessions key's default");
        // Inside the card, in one call: an absent id searched the whole window
        // and its popups (the 2026-12-14 slow-test findings, B).
        Assert.IsFalse(app.ShownIdsIn("SettingsCard").Contains("KeyChanged_sessions"), "a default row is not marked");
        app.Get("Key_closeTab").SetFocus();
        await app.ChordAsync(0x51, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Value("Key_closeTab") == "Ctrl+Shift+Q", Short, "the field took Ctrl+Shift+Q");
        Assert.IsTrue(app.IsShown("KeyChanged_closeTab"), "the changed row is marked");
        Assert.IsTrue(app.IsShown("KeyReset_closeTab"), "the changed row has its way back");

        // A clash is said at once; OK refuses it and shows the Keyboard page.
        app.Get("Key_find").SetFocus();
        await app.ChordAsync(0x54, ctrl: true, shift: true);
        await AppDriver.WaitAsync(
            () => app.Text("SettingsMessage") == "find: Ctrl+Shift+T is already new tab", Short, "the clash is named");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => !app.ShownIdsIn("SettingsCard").Contains("Key_find"), Short, "another page shows");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.IsShown("Key_find"), Short, "OK refused and showed the Keyboard page");
        Assert.IsTrue(app.IsShown("SettingsCard"), "the dialog stays");
        app.Invoke("KeyReset_find");
        await AppDriver.WaitAsync(() => app.Value("Key_find") == "Ctrl+Shift+F", Short, "↺ put find's key back");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            JsonElement keys = document.RootElement.GetProperty("keys");
            Assert.AreEqual(1, keys.EnumerateObject().Count(), $"only the changed key is saved: {keys}");
            Assert.AreEqual("Ctrl+Shift+Q", keys.GetProperty("closeTab").GetString(), "close tab's key is saved");
        }

        // The old key is no longer the app's; the new one is, from the terminal too.
        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await AppDriver.PauseAsync(500); // A negative window: the old key must not ask.
        Assert.IsFalse(app.IsShown("ConfirmText"), "Ctrl+Shift+W no longer closes a tab");
        await app.ChordAsync(0x51, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("ConfirmText"), "Ctrl+Shift+Q asked to close the tab");
        Assert.AreEqual($"close {title}?", app.Text("ConfirmText"), "the close question");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the tab");

        // Cancel keeps nothing: the next open shows the saved keys.
        await app.OpenSettingsAsync();
        Assert.AreEqual("Ctrl+Shift+Q", app.Value("Key_closeTab"), "close tab keeps its saved key");
        Assert.IsTrue(app.IsShown("KeyChanged_closeTab"), "close tab is still marked");
        app.Get("Key_sessions").SetFocus();
        await app.ChordAsync(0x4F, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Value("Key_sessions") == "Ctrl+Shift+O", Short, "the field took Ctrl+Shift+O");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "Cancel closes the card");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.IsFalse(document.RootElement.GetProperty("keys").TryGetProperty("sessions", out _), "Cancel saved nothing");
        }

        await app.OpenSettingsAsync();
        Assert.AreEqual("Shift+Tab", app.Value("Key_sessions"), "the sessions key is the saved one");
        Assert.IsFalse(app.IsShown("KeyChanged_sessions"), "and not marked");

        // Put back every key, then OK: no key is saved and Ctrl+Shift+W asks again.
        app.Invoke("KeysPutBackButton");
        await AppDriver.WaitAsync(() => !app.IsShown("KeyChanged_closeTab"), Short, "every mark is gone");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.IsTrue(
                !document.RootElement.TryGetProperty("keys", out JsonElement keys) || !keys.EnumerateObject().Any(),
                "no key is saved");
        }

        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x57, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("ConfirmText"), "Ctrl+Shift+W asks again");
        app.ConfirmCancel();
        await AppDriver.WaitAsync(() => !app.IsShown("ConfirmText"), Short, "Cancel keeps the tab");

        // Backspace in a key box is no key; a command that had none takes one.
        await app.OpenSettingsAsync();
        app.Get("Key_sessions").SetFocus();
        await app.ChordAsync(0x08);
        await AppDriver.WaitAsync(() => app.Value("Key_sessions") == "none", Short, "Backspace set the sessions key to none");
        Assert.IsTrue(app.IsShown("KeyChanged_sessions"), "no key is a change from Shift+Tab");
        AutomationElement keyList = app.Get("KeyboardScroll");
        var keyScroll = (ScrollPattern)keyList.GetCurrentPattern(ScrollPattern.Pattern);
        foreach (double percent in new[] { 0.0, 25.0, 50.0, 75.0, 100.0 })
        {
            // Key_settings is far down the list: scroll it into view first.
            keyScroll.SetScrollPercent(ScrollPattern.NoScroll, percent);
            await AppDriver.PauseAsync(200);
            Rect settingsBox = app.Get("Key_settings").Current.BoundingRectangle;
            if (!settingsBox.IsEmpty && keyList.Current.BoundingRectangle.Contains(settingsBox))
            {
                break;
            }
        }

        app.Get("Key_settings").SetFocus();
        await app.ChordAsync(0x53, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.Value("Key_settings") == "Ctrl+Shift+S", Short, "the field took Ctrl+Shift+S");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closes");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            JsonElement keys = document.RootElement.GetProperty("keys");
            Assert.AreEqual(2, keys.EnumerateObject().Count(), $"only the two changed keys are saved: {keys}");
            Assert.AreEqual("none", keys.GetProperty("sessions").GetString(), "the sessions key is saved as none");
            Assert.AreEqual("Ctrl+Shift+S", keys.GetProperty("settings").GetString(), "the settings key is saved");
        }

        await term.ClickAsync(5, 2);
        await app.ChordAsync(0x09, shift: true);
        await AppDriver.PauseAsync(500); // A negative window: the drawer must not open.
        Assert.IsFalse(app.IsShown("SessionDrawer"), "Shift+Tab is the shell's again");
        await app.ChordAsync(0x53, ctrl: true, shift: true);
        await WaitChordAsync(app, () => app.IsShown("SettingsCard"), "Ctrl+Shift+S opened Settings");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "Cancel closes the card");
        (IntPtr menu, _, _) = await TabMenuAsync(app);
        Assert.AreEqual("Ctrl+Shift+S", (await app.WaitMenuItemAsync("Settings…", Short)).Current.AcceleratorKey, "the tab menu names the new key");
        await CloseTabMenuAsync(app, menu);
    }

    [TestMethod]
    public async Task Connected_tab_paste_box_scrolling_and_cursor()
    {
        // Part 1: The_paste_box_takes_the_keyboard
        (AppDriver app, Term page) = await ConnectedAsync();
        await using (app)
        {
            {
            DataObject? original = SnapshotClipboard();
            string pasted = $"/tmp/acc-paste-{Guid.NewGuid():N}.txt";
            try
            {
                await page.RunAsync($"cat > {pasted}");
                SetClipboardText("one\ntwo");
                await app.ChordAsync(
                    0x56,
                    ctrl: true,
                    shift: true,
                    until: () => app.Find("PasteBoxText") is not null); // Ctrl+Shift+V
                AutomationElement box = await PasteBoxAsync(app);
                Assert.AreEqual(
                    PasteBoxWindow(app),
                    app.FocusedHwnd(),
                    "the paste box's window has the focus");
                Assert.IsTrue(app.Get("PasteBoxPaste").Current.HasKeyboardFocus, "Paste is pre-selected");

                await app.KeyAsync(0x0D);
                await AppDriver.WaitAsync(
                    () => app.Find("PasteBoxText") is null,
                    Short,
                    "Enter pastes");

                // cat's last line has no line terminator: Enter completes it,
                // then Ctrl+D is the only EOF the shell never sees.
                await page.EnterAsync();
                await page.CtrlAsync('d');
                await page.RunAsync("echo cat-done-$((1+1))");
                await page.WaitForAsync("cat-done-2");
                await page.RunAsync(
                    $"echo one-$(grep -c '^one$' {pasted}) two-$(grep -c '^two$' {pasted})");
                await page.WaitForAsync("one-1 two-1");

                await page.RunAsync($"cat > {pasted}");
                SetClipboardText("three\nfour");
                await app.ChordAsync(
                    0x56,
                    ctrl: true,
                    shift: true,
                    until: () => app.Find("PasteBoxText") is not null); // Ctrl+Shift+V
                box = await PasteBoxAsync(app);
                box.SetFocus();
                await app.KeyAsync(0x0D);
                // The posted Enter may still be queued: wait for the third line
                // rather than read once (vetting L-10).
                await AppDriver.WaitAsync(
                    () => ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).Current.Value
                        .ReplaceLineEndings("\n").Split('\n').Length == 3,
                    Short,
                    "Enter in the text adds a line");
                Assert.IsNotNull(app.Find("PasteBoxText"), "Enter in the text keeps the box open");
                await app.ChordAsync(0x0D, ctrl: true);
                await AppDriver.WaitAsync(
                    () => app.Find("PasteBoxText") is null,
                    Short,
                    "Ctrl+Enter pastes");

                await page.EnterAsync();
                await page.CtrlAsync('d');
                await page.RunAsync("echo cat-done-$((2+2))");
                await page.WaitForAsync("cat-done-4");
                await page.RunAsync(
                    $"echo three-$(grep -c '^three$' {pasted}) four-$(grep -c '^four$' {pasted})");
                await page.WaitForAsync("three-1 four-1");
                await page.CtrlAsync('c');

                // Escape closes the paste box and sends nothing.
                SetClipboardText("pasted-x-7\npasted-y-7");
                await app.ChordAsync(
                    0x56,
                    ctrl: true,
                    shift: true,
                    until: () => app.Find("PasteBoxText") is not null); // Ctrl+Shift+V
                _ = await PasteBoxAsync(app);
                await app.KeyAsync(0x1B);
                await AppDriver.WaitAsync(
                    () => app.Find("PasteBoxText") is null,
                    Short,
                    "Escape cancels the box");

                // A paste would sit in the shell's line editor; clear it so its
                // echo is the only trace left on screen.
                await page.CtrlAsync('c');
                await page.RunAsync("echo esc-$((40+2))");
                await page.WaitForAsync("esc-42");
                Assert.IsFalse(page.Text().Contains("pasted-", StringComparison.Ordinal), "Escape sent nothing");
                Assert.AreEqual(page.Hwnd, app.FocusedHwnd(), "the terminal has the keyboard again");
            }
            finally
            {
                RestoreClipboard(original);
                await RemoveOnFixtureAsync(pasted);
            }
            }

            // Part 2: Input_scrolls_back_to_the_bottom_unless_turned_off
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            await page.RunAsync("seq 1 3000; printf 'end-of-%s' output");
            await page.WaitForAsync("end-of-output");
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            await AppDriver.WaitAsync(
                () => app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal),
                Short,
                "the view is scrolled back");
            await page.WheelAsync(up: false, ctrl: false);
            Assert.IsTrue(await app.PostedMessagesTakenAsync(Short), "the app took the notch down");
            Assert.IsTrue(
                app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal),
                "one notch down is still scrolled back");

            SetClipboardText("pasted-$((6*7))");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => app.Get("ScrollSeam").Current.HelpText == "terminal"); // Ctrl+Shift+V
            await AppDriver.WaitAsync(
                () => app.Get("ScrollSeam").Current.HelpText == "terminal",
                Short,
                "the keyboard paste jumps to the bottom");
            await page.CtrlAsync('U');

            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            await app.ChordAsync(
                0x2D,
                shift: true,
                until: () => app.Get("ScrollSeam").Current.HelpText == "terminal"); // Shift+Insert
            await AppDriver.WaitAsync(
                () => app.Get("ScrollSeam").Current.HelpText == "terminal",
                Short,
                "Shift+Insert jumps to the bottom");
            await page.CtrlAsync('U');

            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            string scrolled = app.Get("ScrollSeam").Current.HelpText;
            await app.ChordAsync(0x43, ctrl: true, shift: true, until: () => true); // Ctrl+Shift+C
            await app.ChordAsync(0x10, shift: true, until: () => true); // Shift alone
            Assert.AreEqual(scrolled, app.Get("ScrollSeam").Current.HelpText, "copy and Shift do not move the view");

            await app.OpenSettingsAsync();
            Toggle(app, "ScrollToBottomOnInputCheck");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the setting off");
            await app.EscapeAsync();
            await page.CtrlAsync('U');
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            SetClipboardText("kept-scroll-$((4*4))");
            await AppDriver.WaitAsync(
                () => ClipboardText() == "kept-scroll-$((4*4))",
                Short,
                "the paste payload");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => page.Text().Contains("kept-scroll-$((4*4))", StringComparison.Ordinal));
            await AppDriver.PauseAsync(300); // negative window: a paste must not move the view in this time
            Assert.IsTrue(app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal), "off: a paste keeps the view");
            await page.CtrlAsync('U');
            await page.TypeAsync("x");
            await AppDriver.PauseAsync(300); // negative window: typing must not move the view in this time
            Assert.IsTrue(app.Get("ScrollSeam").Current.HelpText.Contains("scrolled back", StringComparison.Ordinal), "off: typing keeps the view");

            await app.OpenSettingsAsync();
            Toggle(app, "ScrollToBottomOnInputCheck");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the setting back on");
            await app.EscapeAsync();

            // The terminal's answers to the app (a cursor-position reply to
            // \e[6n) are not input: they must not pull a scrolled-back view down.
            string Seam() => app.Get("ScrollSeam").Current.HelpText;
            // A marker of its own: the host already printed `3000` above, so a
            // wait for it would be true before this command's output arrives.
            // The sleep 2 lets the view be scrolled back before the first query;
            // a pull-down by any reply stays, so the queries need no gap between
            // them (0.2 s each was 3 s; the 2026-12-14 slow-test findings, B).
            await page.RunAsync(
                "seq 1 3000; echo cpr-marker-$((3*4)); sleep 2; n=0; for i in $(seq 1 15); do printf '\\e[6n'; if IFS= read -rsd R -t 2 r; then n=$((n+1)); fi; done; echo replies-$n");
            await page.WaitForAsync("cpr-marker-12");
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            try
            {
                await AppDriver.WaitAsync(() => Seam().Contains("scrolled back", StringComparison.Ordinal), Short, "scrolled back");
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    $"{ex.Message}; seam={Seam()}; wheel presses:\n{TraceTail(app.TracePath(".press.txt"), 10, "msg=0x020A")}",
                    ex);
            }

            await page.WaitForAsync("replies-15", TimeSpan.FromSeconds(15));
            Assert.IsTrue(Seam().Contains("scrolled back", StringComparison.Ordinal), "a cursor-position report pulled the view down");

            await page.KeyAsync(0x58, 0x2D);
            await AppDriver.WaitAsync(() => Seam() == "terminal", Short, "a typed key snaps");
            await page.CtrlAsync('u');

            // A paste in the alternate screen is harmless: it closes nothing.
            await page.RunAsync("printf '\\e[?1049h'");
            for (int i = 0; i < 10; i++)
            {
                await page.WheelAsync(up: true, ctrl: false);
            }

            SetClipboardText("alt-paste-$((3*3))");
            await app.ChordAsync(
                0x56,
                ctrl: true,
                shift: true,
                until: () => page.Text().Contains("alt-paste-$((3*3))", StringComparison.Ordinal));
            await AppDriver.PauseAsync(300);
            await page.RunAsync("printf '\\e[?1049l'");
            StringAssert.StartsWith(app.Text("StatusLine"), "connected", "a paste in the alternate screen closes nothing");
            Assert.IsTrue(app.Get("ScrollSeam").Current.HelpText.StartsWith("terminal", StringComparison.Ordinal));
        }

            // Part 3: The_scrollback_follows_the_setting
        {
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            Term oldTab = await app.ActiveTerminalAsync();
            await oldTab.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await oldTab.WaitForAsync("ready-42");
            await oldTab.RunAsync("seq 1 6000; echo old-end");
            await oldTab.WaitForAsync("old-end");
            await app.OpenSettingsAsync();
            app.SetValue("ScrollbackLinesField", "2000");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the scrollback setting");
            await app.EscapeAsync();

            app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null && app.Pills().Length == 1, Short, "the dialog from + with one tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            Term newTab = await app.ActiveTerminalAsync();
            await newTab.RunAsync("seq 1 6000; echo new-end");
            await newTab.WaitForAsync("new-end");

            Assert.AreNotEqual(oldTab.Hwnd, newTab.Hwnd, "each tab has its own terminal");
            int rows = Grid(app).Rows;
            int newOldest = OldestNumber(newTab.Text());
            Assert.IsTrue(
                Math.Abs(newOldest - (4003 - rows)) <= 3,
                $"new tab oldest {newOldest}, expected {4003 - rows} ± 3");

            AppDriver.Click(app.Pills()[0]);
            await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus == "on", Short, "the first pill is selected");
            Term shown = await app.ActiveTerminalAsync();
            Assert.AreEqual(oldTab.Hwnd, shown.Hwnd, "the first tab is shown");
            Assert.AreEqual(1, OldestNumber(shown.Text()), "the tab opened before the change keeps 10,000");
            Assert.AreNotEqual(newTab.Text(), shown.Text(), "two tabs, two buffers");

            await app.OpenSettingsAsync();
            app.SetValue("ScrollbackLinesField", "10000");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the setting restored");
        }

            // Part 4: Closing_a_flooding_tab_keeps_the_app_up
        {
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closed");
            { string closing = app.PillTitle(1); await app.ClosePillAsync(1); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            { string closing = app.PillTitle(0); await app.ClosePillAsync(0); Assert.AreEqual($"close {closing}?", await app.WaitConfirmAsync()); app.ConfirmYes(); }
            await AppDriver.WaitAsync(() => app.PillCount() == 0, Short, "the last part's tabs closed");
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            for (int round = 1; round <= 2; round++) // two rounds: the crash was on the first close (vetting L-7)
            {
                if (round > 1)
                {
                    app.Invoke("EmptyNewConnection");
                    await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the new-connection dialog");
                    _ = await app.ConnectAsync(Modern, password: Password);
                    page = await app.ActiveTerminalAsync();
                }

                await page.RunAsync("cat /dev/urandom | base64");
                // Closing while the server is still flooding it: wait until the
                // screen is full of output instead of guessing 1.5 s.
                await AppDriver.WaitAsync(
                    () => page.VisibleText().Length > 2000,
                    TimeSpan.FromSeconds(5),
                    "the flood to fill the screen");
                string floodTitle = app.PillTitle(app.Pills().Length - 1);
                await app.ClosePillAsync(^1);
                Assert.AreEqual($"close {floodTitle}?", await app.WaitConfirmAsync());
                app.ConfirmYes();
                // The tab going first anchors the window on the teardown, which
                // is what the crash was in (vetting L-7).
                await AppDriver.WaitAsync(() => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"), Short, "the closed tab gone");
                await AppDriver.PauseAsync(1000); // the teardown window
                Assert.IsFalse(app.HasExited, $"the app ended when a flooding tab was closed (round {round})");
            }
        }

            // Part 5: The_cursor_follows_its_setting
        {
            File.WriteAllText(Path.Combine(_directory, "known_hosts"), string.Concat(FixturePorts.Select(port => KnownHostLine(port))));
            DeleteSessions();
            File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
            TryDelete(Path.Combine(_directory, "keys"));
            AppDriver.DeleteCredentials(app.CredentialPrefix);
            await app.OpenNewConnectionAsync();
            _ = await app.ConnectAsync(Modern, password: Password);
            page = await app.ActiveTerminalAsync();
            await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
            await page.WaitForAsync("ready-42");
            await app.OpenSettingsAsync();
            app.Invoke("SettingsPageAppearance");
            await AppDriver.WaitAsync(() => app.Find("CursorShapeCombo") is not null, Short, "the appearance page");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");
            // A fixed prompt puts the cursor at a known column (8) for the
            // pixel reads, with no timing between the command and the capture.
            await page.RunAsync("PS1='PROMPT> '");
            await page.RunAsync("clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the prompt");

            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
            await AppDriver.WaitAsync(
                () => app.Find("CursorShapeCombo") is not null && app.Find("CursorBlinkCheck") is not null,
                Short,
                "the cursor rows");
            Rect card = app.Find("SettingsCard")!.Current.BoundingRectangle;
            Rect shape = app.Find("CursorShapeCombo")!.Current.BoundingRectangle;
            Rect blink = app.Find("CursorBlinkCheck")!.Current.BoundingRectangle;
            Assert.IsTrue(card.Contains(shape) && card.Contains(blink), "the cursor rows are inside the settings card");
            Assert.AreEqual(shape.Left, blink.Left, 0.5, "the cursor rows line up");
            app.SelectCombo("CursorShapeCombo", "bar");
            if (ToggleOf(app, "CursorBlinkCheck") == ToggleState.On)
            {
                Toggle(app, "CursorBlinkCheck");
            }

            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "settings saved");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed");

            await page.RunAsync("clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the cleared prompt");
            TerminalPixels? previousBar = null;
            TerminalPixels bar = await PixelsAsync(
                () => page.CaptureAsync("PROMPT>", 0, 0).GetAwaiter().GetResult(),
                shot =>
                {
                    (string[] pixels, int width) = CursorCell(shot, 8);
                    bool stable = previousBar is not null && PromptRow(shot) == PromptRow(previousBar);
                    previousBar = shot;
                    return stable && PromptPainted(shot) && BarColumn(pixels, width) >= 0;
                },
                "the bar cursor is painted");
            (string[] barPixels, int barWidth) = CursorCell(bar, 8);
            AssertBarCursor(barPixels, barWidth, $"{bar}; line '{page.Text().Trim()}'");

            // The server resets the cursor (a shell's prompt, vim's exit): the setting's
            // bar comes back, not the terminal's built-in default (the user, 2026-12-08).
            // Its own prompt: the wait is false until the reset has run.
            await page.RunAsync("PS1='RESETS> '; printf '\\033[0 q'; clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "RESETS>", Short, "the reset prompt");
            TerminalPixels? previousReset = null;
            TerminalPixels afterReset = await PixelsAsync(
                () => page.CaptureAsync("RESETS>", 0, 0).GetAwaiter().GetResult(),
                shot =>
                {
                    (string[] pixels, int width) = CursorCell(shot, 8);
                    bool stable = previousReset is not null && PromptRow(shot) == PromptRow(previousReset);
                    previousReset = shot;
                    return stable && PromptPainted(shot) && BarColumn(pixels, width) >= 0;
                },
                "the bar cursor after a reset");
            (string[] resetPixels, int resetWidth) = CursorCell(afterReset, 8);
            AssertBarCursor(resetPixels, resetWidth, $"after a reset: {afterReset}; line '{page.Text().Trim()}'");
            await page.RunAsync("PS1='PROMPT> '; clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the prompt back after the reset");

            await app.OpenSettingsAsync();
            await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card again");
            // Scope the second page by its card: a closed page must not answer.
            AutomationElement cardAgain = app.Find("SettingsCard")!;
            SelectComboItem(InCard(cardAgain, "CursorShapeCombo"), "underline");
            ((InvokePattern)InCard(cardAgain, "ApplySettingsButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await AppDriver.WaitAsync(
                () => File.ReadAllText(app.SettingsPath).Contains("\"cursorShape\": \"underline\"", StringComparison.Ordinal),
                Short,
                "the underline is saved");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("SettingsCard") is null, Short, "the settings card closed again");

            await page.RunAsync("clear");
            await AppDriver.WaitAsync(() => page.Text().Trim() == "PROMPT>", Short, "the cleared prompt again");
            TerminalPixels? previousUnderline = null;
            TerminalPixels underline = await PixelsAsync(
                () => page.CaptureAsync("PROMPT>", 0, 0).GetAwaiter().GetResult(),
                shot =>
                {
                    (string[] pixels, int width) = CursorCell(shot, 8);
                    bool stable = previousUnderline is not null && PromptRow(shot) == PromptRow(previousUnderline);
                    previousUnderline = shot;
                    return stable && PromptPainted(shot) && HasUnderline(pixels, width);
                },
                "the underline cursor is painted");
            (string[] underlinePixels, int underlineWidth) = CursorCell(underline, 8);
            AssertUnderlineCursor(underlinePixels, underlineWidth, $"{underline}; line '{page.Text().Trim()}'");
        }
        }
    }

    /// <summary>The top-level window the paste box is in.</summary>
    private static IntPtr PasteBoxWindow(AppDriver app)
    {
        foreach (IntPtr hwnd in app.TopLevelWindows())
        {
            try
            {
                if (AutomationElement.FromHandle(hwnd).FindFirst(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "PasteBoxText")) is not null)
                {
                    return hwnd;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Closed while looking.
            }
        }

        Assert.Fail("the paste box's window is not found");
        return IntPtr.Zero;
    }

    /// <summary>The paste box's text field, once it shows.</summary>
    private static async Task<AutomationElement> PasteBoxAsync(AppDriver app)
    {
        AutomationElement? box = null;
        await AppDriver.WaitAsync(() => (box = app.Find("PasteBoxText")) is not null, Short, "the paste box");
        return box!;
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Ctrl_click_opens_a_link_and_nothing_else()
    {
        string opened = Path.Combine(_directory, "opened.txt");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_OPEN_URI"] = opened });
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("printf 'see https://example.com/x now\\n'; printf 'file:///C:/Windows/win.ini\\n'");
        await page.WaitForAsync("file:///C:/Windows/win.ini");

        (double x, double y) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmLButtonDown, x, y, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, x, y, 8);
        await AppDriver.WaitAsync(
            () => AppDriver.ReadShared(opened).Contains("https://example.com/x", StringComparison.Ordinal),
            Short,
            "the https link");
        string one = AppDriver.ReadShared(opened);
        StringAssert.Contains(one, "https://example.com/x");
        Assert.IsFalse(one.Contains("file:", StringComparison.Ordinal), "only the https line opened");

        (double fx, double fy) = page.CellCenter("file:///C:/Windows/win.ini", 8);
        await page.MouseAsync(Term.WmLButtonDown, fx, fy, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, fx, fy, 8);
        await AppDriver.PauseAsync(500);
        StringAssert.Contains(AppDriver.ReadShared(opened), "https://example.com/x");
        Assert.IsFalse(AppDriver.ReadShared(opened).Contains("file:", StringComparison.Ordinal), "file: never opens");

        await page.MouseAsync(Term.WmLButtonDown, x, y, 1);
        await page.MouseAsync(Term.WmLButtonUp, x, y, 0);
        await AppDriver.PauseAsync(500);
        Assert.IsFalse(AppDriver.ReadShared(opened).Contains("example.com/x\nhttps", StringComparison.Ordinal), "a plain click opens nothing");

        await page.RunAsync("printf '\\e[?1000h'; cat -v");
        await AppDriver.PauseAsync(300);
        (double tx, double ty) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmLButtonDown, tx, ty, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, tx, ty, 8);
        await AppDriver.WaitAsync(
            () => Occurrences(AppDriver.ReadShared(opened), "https://example.com/x") >= 2,
            Short,
            "a Ctrl+click on a link opens it in a tracking program");

        (double nx, double ny) = page.CellCenter("now", 0);
        await page.MouseAsync(Term.WmLButtonDown, nx, ny, 1 | 8);
        await page.MouseAsync(Term.WmLButtonUp, nx, ny, 8);
        await AppDriver.WaitAsync(
            () => Occurrences(page.Text(), "^[[M") >= 2,
            Short,
            "a Ctrl+click off a link still goes to the program");
        Assert.AreEqual(2, Occurrences(page.Text(), "^[[M"), "the link's click never reached the program");
        await page.RunAsync("printf '\\e[?1000l'");
    }

    [TestMethod]
    public async Task Hovering_a_link_underlines_it_and_shows_the_hand()
    {
        string hoverTrace = Path.Combine(_directory, "hover.txt");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        // Smaller than a 1280 x 752 desktop, so the window moves off the real
        // pointer and still shows its bottom row, which the test hovers (focus 705).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 600, false), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_HOVER_TRACE"] = hoverTrace });
        app.MoveOffRealPointer();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        // After a clear, on the top rows, and built from pieces so only the
        // output holds the text the pictures and the hover find: on a
        // 1280 x 752 desktop the hover missed the link otherwise (gate 694).
        await page.RunAsync(
            "clear; printf 'see https://example.com/%s now\\n' x; " +
            "printf '\\e]8;;https://osc.example/y\\e\\\\%s here\\e]8;;\\e\\\\ plain\\n' click");
        await page.WaitForAsync("click here plain");

        int[] urlCells = [.. Enumerable.Range(0, 21)];
        int[] oscCells = [.. Enumerable.Range(0, 10)];
        // The buffer holds the text before the renderer has painted it (the
        // VM's software renderer lags): the "before" pictures wait for paint.
        int[] urlInked = [.. urlCells, 22, 23, 24];
        TerminalPixels urlBefore = await PaintedAsync(() => Shot(page, "https://example.com/x"), urlInked, [21], "the URL line is painted");
        string[][] urlBeforeCells = CellsOf(urlBefore, urlCells);
        TerminalPixels oscBefore = await PaintedAsync(() => Shot(page, "click here"), [0, 1, 2, 3, 4, 6, 7, 8, 9, 11, 12, 13, 14, 15], [10], "the OSC 8 line is painted");
        string[][] oscBeforeCells = CellsOf(oscBefore, oscCells);

        (double ux, double uy) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmMouseMove, ux, uy, 0);
        try
        {
            await AppDriver.WaitAsync(
                () => AllCellsDiffer(urlBeforeCells, Shot(page, "https://example.com/x"), urlCells),
                Short,
                "the whole link is underlined");
        }
        catch (TimeoutException timeout)
        {
            // What the test saw, for the next time (nightly 703).
            TerminalPixels seen = Shot(page, "https://example.com/x");
            string changed = string.Join(",", urlCells.Where(column => !CellPixels(seen, column).SequenceEqual(urlBeforeCells[column])));
            throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{timeout.Message}; mouse at ({ux:F1}, {uy:F1}); changed cells: [{changed}]; hover trace: {LastTraceLine(hoverTrace)}; {app.RealPointerReport()}; {seen.Geometry}; screen: {AppDriver.ScreenShot("underline")}; capture: {seen.SaveForFailure("underline")}"), timeout);
        }
        TerminalPixels urlHovered = Shot(page, "https://example.com/x");
        Assert.IsTrue(
            CellPixels(urlHovered, 22).SequenceEqual(CellPixels(urlBefore, 22)),
            "the underline ends with the link; " + DiffReport(urlBefore, urlHovered, [0, 6, 20, 21, 22, 23, 24]));
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor hand", Short, "the hand over a link");

        (double nx, double ny) = page.CellCenter("now", 1);
        await page.MouseAsync(Term.WmMouseMove, nx, ny, 0);
        await AppDriver.WaitAsync(
            () => AllCellsMatch(urlBeforeCells, Shot(page, "https://example.com/x"), urlCells),
            Short,
            "moving off takes the underline away");
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor default", Short, "the arrow off a link");

        (double ox, double oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await AppDriver.WaitAsync(
            () => AllCellsDiffer(oscBeforeCells, Shot(page, "click here"), oscCells),
            Short,
            "the whole link is underlined (OSC 8)");
        TerminalPixels oscHovered = Shot(page, "click here");
        Assert.IsTrue(
            CellPixels(oscHovered, 11).SequenceEqual(CellPixels(oscBefore, 11)),
            "the underline ends with the link (OSC 8)");
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor hand", Short, "the hand over a link (OSC 8)");

        (double px, double py) = page.CellCenter("click here plain", 11);
        await page.MouseAsync(Term.WmMouseMove, px, py, 0);
        await AppDriver.WaitAsync(
            () => AllCellsMatch(oscBeforeCells, Shot(page, "click here"), oscCells),
            Short,
            "moving off takes the underline away (OSC 8)");
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor default", Short, "the arrow off a link (OSC 8)");

        // The underline goes on leaving the window, on a key, and on a scroll:
        // the mouse leaving, Ctrl (a modifier), Shift+Tab, and a wheel notch.
        await page.RunAsync(
            "clear; PS1=$'\\x68over> '; seq 1 200; printf 'see https://example.com/x now\\n'; echo tail-$((50+2))");
        await page.WaitForAsync("hover>");
        TerminalPixels urlLine = await PaintedAsync(() => page.CaptureVisible("https://example.com/x"), [.. urlCells, 22, 23, 24], [21], "the URL line is painted");
        (double lx, double ly) = page.VisibleCellCenter("https://example.com/x", 6);
        string[][] urlLineCells = CellsOf(urlLine, urlCells);

        // Hover the bottom row's link and wait for its underline; a timeout says
        // what the test saw (nightly 703: one of these steps failed unexplained).
        async Task UnderlinedAsync(string what)
        {
            await page.MouseAsync(Term.WmMouseMove, lx, ly, 0);
            try
            {
                await AppDriver.WaitAsync(
                    () => AllCellsDiffer(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
                    Short,
                    what);
            }
            catch (TimeoutException timeout)
            {
                TerminalPixels seen = page.CaptureVisible("https://example.com/x");
                string changed = string.Join(",", urlCells.Where(column => !CellPixels(seen, column).SequenceEqual(urlLineCells[column])));
                throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{timeout.Message}; mouse at ({lx:F1}, {ly:F1}); changed cells: [{changed}]; hover trace: {TraceTail(hoverTrace, 5).Replace("\n", " | ", StringComparison.Ordinal)}; {app.RealPointerReport()}; {seen.Geometry}; screen: {AppDriver.ScreenShot("underline")}; capture: {seen.SaveForFailure("underline")}"), timeout);
            }
        }

        await UnderlinedAsync("the whole link is underlined on the bottom row");

        await page.KeyAsync(0x11, 0x1D);
        await AppDriver.PauseAsync(500); // negative window: Ctrl is a modifier and must keep the underline
        Assert.IsTrue(
            AllCellsDiffer(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
            "Ctrl keeps the underline");

        await page.MouseAsync(0x2A3, 0, 0, 0); // WM_MOUSELEAVE
        try
        {
            await AppDriver.WaitAsync(
                () => AllCellsMatch(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
                Short,
                "leaving takes the underline away");
        }
        catch (TimeoutException)
        {
            Assert.Fail("leaving takes the underline away; " +
                DiffReport(urlLine, page.CaptureVisible("https://example.com/x"), [0, 6, 20, 21, 22]) +
                "; hover trace: " + TraceTail(hoverTrace, 5).Replace("\n", " | ", StringComparison.Ordinal));
        }

        await UnderlinedAsync("the whole link is underlined again after leaving");
        await page.KeyAsync(0x58, 0x2D);
        await AppDriver.WaitAsync(
            () => AllCellsMatch(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
            Short,
            "a key takes the underline away");
        await page.CtrlAsync('u');

        await UnderlinedAsync("the whole link is underlined again after a key");
        await page.WheelAsync(up: true, ctrl: false);
        await AppDriver.WaitAsync(
            () => !page.VisibleText().Contains("see https", StringComparison.Ordinal),
            Short,
            "the link scrolls off screen");
        await page.WheelAsync(up: false, ctrl: false);
        await AppDriver.WaitAsync(
            () => page.VisibleText().Contains("see https", StringComparison.Ordinal),
            Short,
            "the link scrolls back");
        await AppDriver.WaitAsync(
            () => AllCellsMatch(urlLineCells, page.CaptureVisible("https://example.com/x"), urlCells),
            Short,
            "scrolling takes the underline away");
    }

    [TestMethod]
    public async Task An_osc8_link_says_where_it_goes()
    {
        string hoverTrace = Path.Combine(_directory, "hover.txt");
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_HOVER_TRACE"] = hoverTrace });
        Console.WriteLine(app.RealPointerReport());
        app.MoveOffRealPointer();
        Console.WriteLine(app.RealPointerReport());
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync(
            "printf 'see https://example.com/x now\\n'; " +
            "printf '\\e]8;;https://osc.example/y\\e\\\\click here\\e]8;;\\e\\\\ plain\\n'; " +
            "printf '\\e]8;;file:///C:/x.txt\\e\\\\file link\\e]8;;\\e\\\\ tail\\n'");
        await page.WaitForAsync("file link tail");

        (double ox, double oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, $"the link 'click here' at column 3 (x={ox:0}, y={oy:0})", "an OSC 8 link shows where it goes");

        System.Windows.Rect tip = TipWindow(app.Get("LinkTip"));
        System.Windows.Rect terminal = page.Element.Current.BoundingRectangle;
        System.Windows.Rect link = page.RectOf("click here");
        double cellWidth = page.CellWidth("click here");
        var cell = new System.Windows.Rect(
            ox - (cellWidth / 2), oy - (link.Height / 2), cellWidth, link.Height);
        cell.Offset(terminal.X, terminal.Y);
        Assert.IsTrue(terminal.Contains(tip), "the tip stays inside the terminal");
        Assert.IsFalse(tip.IntersectsWith(cell), "the tip never covers the link");

        (double px, double py) = page.CellCenter("click here plain", 11);
        await page.MouseAsync(Term.WmMouseMove, px, py, 0);
        await AppDriver.WaitAsync(() => app.Find("LinkTip") is null, Short, "moving off hides the tip");

        (double ux, double uy) = page.CellCenter("https://example.com/x", 6);
        await page.MouseAsync(Term.WmMouseMove, ux, uy, 0);
        page.AskCursor();
        await AppDriver.WaitAsync(() => LastTraceLine(hoverTrace) == "cursor hand", Short, "the hand over the detected URL");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the hand: twice the tip's delay
        Assert.IsNull(app.Find("LinkTip"), "a detected URL has no tooltip");

        (double fx, double fy) = page.CellCenter("file link", 5);
        await page.MouseAsync(Term.WmMouseMove, fx, fy, 0);
        page.AskCursor();
        await AppDriver.WaitAsync(
            () => LastTraceLine(hoverTrace) == "cursor default",
            Short,
            "a link that cannot open has no hand");
        await AppDriver.PauseAsync(1000); // negative window, anchored on the arrow: twice the tip's delay
        Assert.IsNull(app.Find("LinkTip"), "a link that cannot open has no tooltip");

        (ox, oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, $"the link 'click here' at column 3 (x={ox:0}, y={oy:0})", "the tip comes back");
        await page.MouseAsync(0x2A3, 0, 0, 0); // WM_MOUSELEAVE
        await AppDriver.WaitAsync(() => app.Find("LinkTip") is null, Short, "leaving hides the tip");

        (ox, oy) = page.CellCenter("click here", 3);
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, $"the link 'click here' at column 3 (x={ox:0}, y={oy:0})", "the tip before the tab change");

        await app.OpenNewConnectionAsync();
        _ = await app.ConnectAsync(Modern, password: Password);
        Term second = await app.ActiveTerminalAsync();
        Assert.AreNotEqual(page.Hwnd, second.Hwnd, "the second tab has its own terminal");
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the first tab is back");
        await page.MouseAsync(Term.WmMouseMove, ox, oy, 0);
        await WaitForLinkTipAsync(
            app, hoverTrace, "the link 'click here' on the first tab", "the tip on the first tab again");
        AppDriver.Click(app.Pills()[1]);
        await AppDriver.WaitAsync(() => app.Find("LinkTip") is null, Short, "changing the tab hides the tip");
    }

    /// <summary>A LinkTip wait's timeout, plus the hover trace and the cell the mouse was moved to.</summary>
    private static async Task WaitForLinkTipAsync(AppDriver app, string hoverTrace, string where, string what)
    {
        try
        {
            await AppDriver.WaitAsync(() => app.Find("LinkTip") is not null, Short, what);
        }
        catch (TimeoutException exception)
        {
            string trace = TraceTail(hoverTrace, 5);
            throw new AssertFailedException(
                $"{exception.Message}{Environment.NewLine}the mouse was over {where}; the last five hover trace lines:" +
                $"{Environment.NewLine}{trace}{Environment.NewLine}the real pointer: {app.RealPointerReport()}");
        }
    }

    private static TerminalPixels Shot(Term page, string reference) =>
        page.CaptureAsync(reference, 0, 0).GetAwaiter().GetResult();

    /// <summary>The rectangle of the top-level window holding an element (the tip's card, not just its text).</summary>
    private static System.Windows.Rect TipWindow(AutomationElement element)
    {
        AutomationElement walk = element;
        while (walk.Current.NativeWindowHandle == 0)
        {
            AutomationElement? parent = TreeWalker.RawViewWalker.GetParent(walk);
            if (parent is null || parent == AutomationElement.RootElement)
            {
                break;
            }

            walk = parent;
        }

        return walk.Current.BoundingRectangle;
    }

    private static string[] CellPixels(TerminalPixels shot, int column) => [.. shot.CellPixels(column, 0)];

    private static string[][] CellsOf(TerminalPixels shot, int[] columns) =>
        [.. columns.Select(column => CellPixels(shot, column))];

    private static bool AllCellsDiffer(string[][] before, TerminalPixels now, int[] columns)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            if (before[i].SequenceEqual(now.CellPixels(columns[i], 0)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A capture once the row is painted as expected: every <paramref name="inked"/>
    /// cell has more than one colour, every <paramref name="blank"/> cell has one,
    /// and two captures in a row agree on all of them.
    /// </summary>
    private static async Task<TerminalPixels> PaintedAsync(Func<TerminalPixels> shot, int[] inked, int[] blank, string what)
    {
        TerminalPixels? last = null;
        TerminalPixels? painted = null;
        int[] all = [.. inked, .. blank];
        await AppDriver.WaitAsync(
            () =>
            {
                TerminalPixels now = shot();
                bool done = last is not null &&
                    all.All(column => last.CellPixels(column, 0).SequenceEqual(now.CellPixels(column, 0))) &&
                    inked.All(column => now.CellPixels(column, 0).Distinct().Count() > 1) &&
                    blank.All(column => now.CellPixels(column, 0).Distinct().Count() == 1);
                last = now;
                painted = done ? now : null;
                return done;
            },
            Short,
            what).ContinueWith(
                wait =>
                {
                    if (wait.Exception?.InnerException is TimeoutException timeout && last is { } seen)
                    {
                        // Which cells were not as expected, for the next time (gate 694).
                        string unpainted = string.Join(",", inked.Where(column => seen.CellPixels(column, 0).Distinct().Count() <= 1));
                        string inkedBlank = string.Join(",", blank.Where(column => seen.CellPixels(column, 0).Distinct().Count() > 1));
                        throw new TimeoutException($"{timeout.Message}; blank where ink was expected: [{unpainted}], ink where blank was expected: [{inkedBlank}]; {seen.Geometry}; screen: {AppDriver.ScreenShot("unpainted")}; capture: {seen.SaveForFailure("unpainted")}", timeout);
                    }

                    wait.GetAwaiter().GetResult();
                },
                TaskScheduler.Default).ConfigureAwait(false);
        return painted!;
    }

    /// <summary>
    /// For a failure message: per cell, how many pixels differ strongly (a
    /// channel moves more than 96, as background to text) and weakly (1–96,
    /// as anti-aliasing), and the widest strong run in one pixel row.
    /// </summary>
    private static string DiffReport(TerminalPixels before, TerminalPixels now, int[] columns)
    {
        var parts = new List<string> { $"capture {now}" };
        foreach (int column in columns)
        {
            string[] a = [.. before.CellPixels(column, 0)];
            string[] b = [.. now.CellPixels(column, 0)];
            int strong = 0, weak = 0;
            int width = Math.Max(1, (int)Math.Round(now.CellWidth));
            int widest = 0, run = 0;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                if (i % width == 0)
                {
                    run = 0;
                }

                int delta = Delta(a[i], b[i]);
                if (delta > 96)
                {
                    strong++;
                    run++;
                    widest = Math.Max(widest, run);
                }
                else
                {
                    run = 0;
                    if (delta > 0)
                    {
                        weak++;
                    }
                }
            }

            parts.Add($"cell {column}: {a.Length}/{b.Length} px, strong {strong}, weak {weak}, widest strong run {widest}");
        }

        return string.Join("; ", parts);
    }

    private static int Delta(string a, string b)
    {
        int max = 0;
        for (int i = 1; i < 7; i += 2)
        {
            max = Math.Max(max, Math.Abs(Convert.ToInt32(a.Substring(i, 2), 16) - Convert.ToInt32(b.Substring(i, 2), 16)));
        }

        return max;
    }

    private static bool AllCellsMatch(string[][] before, TerminalPixels now, int[] columns)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            if (!before[i].SequenceEqual(now.CellPixels(columns[i], 0)))
            {
                return false;
            }
        }

        return true;
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Find_highlights_steps_and_gives_the_keyboard_back()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync(
            "n=nee; for i in $(seq 1 300); do if [ \"$i\" = 50 ] || [ \"$i\" = 250 ]; then echo \"row-$i ${n}dle-a\"; else echo \"row-$i\"; fi; done");
        await page.WaitForAsync("row-300");

        await app.ChordAsync(0x46, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.IsShown("FindField"), Short, "the find field");
        await app.WaitFocusAsync("FindField", "the find field's focus");
        await app.TypeIntoFocusAsync("needle", enter: false);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 2", Short, "the first count");

        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "2 of 2", Short, "Enter steps to the older match");
        Assert.IsTrue(page.VisibleText().Contains("row-50", StringComparison.Ordinal), "the older match is scrolled into view");
        await app.KeyAsync(0x0D);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 2", Short, "the step wraps");

        app.SetValue("FindField", "zzz");
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "no match", Short, "no match");
        Note(app.FocusDiagnosis());
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("FindField"), Short, "Escape closes the find bar");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal's keyboard");
        Assert.AreEqual(string.Empty, page.SelectionText(), "closing a find leaves no selection");

        // The case toggle (Task 3): off matches any case, on the exact case.
        // The tab already holds two "needle-a" rows from the loop above, so
        // "needle" is five matches any case and three of the exact case. The
        // typed line must not spell "needle" in any case either, or its echo
        // adds matches: ${e} and ${E} build the printed words only.
        await page.RunAsync("E=EE; e=ee; echo \"N${e}dle n${e}dle N${E}DLE\"");
        await page.WaitForAsync("Needle needle NEEDLE");
        await app.ChordAsync(0x46, ctrl: true, shift: true);
        await AppDriver.WaitAsync(() => app.IsShown("FindField"), Short, "the find field again");
        await app.WaitFocusAsync("FindField", "the find field's focus again");
        app.SetValue("FindField", "needle");
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 5", Short, "five matches, any case");
        await app.ChordAsync(0x43, alt: true); // Alt+C
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 3", Short, "three matches of the exact case");
        ((TogglePattern)app.Get("FindCaseToggle").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        await AppDriver.WaitAsync(
            () => app.Text("FindResult").EndsWith("of 5", StringComparison.Ordinal),
            Short,
            "the toggle re-runs the search");
    }

    [TestMethod]
    public async Task Find_keys_work_from_any_control_in_the_bar()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync(
            "n=nee; for i in $(seq 1 300); do if [ \"$i\" = 50 ] || [ \"$i\" = 250 ]; then echo \"row-$i ${n}dle-a\"; else echo \"row-$i\"; fi; done");
        await page.WaitForAsync("row-300");
        await app.ChordAsync(0x46, ctrl: true, shift: true);
        await app.WaitFocusAsync("FindField", "the find field's focus");
        await app.TypeIntoFocusAsync("needle", enter: false);
        await AppDriver.WaitAsync(() => app.Text("FindResult") == "1 of 2", Short, "the first count");

        await app.KeyAsync(0x09); // Tab, as a keyboard user leaves the field
        await app.WaitFocusAsync("FindCaseToggle", "Tab moves to Aa");
        await app.KeyAsync(0x20); // Space still presses the focused button
        await AppDriver.WaitAsync(
            () => ((TogglePattern)app.Get("FindCaseToggle").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On,
            Short,
            "Space on Aa still toggles it");
        await app.KeyAsync(0x0D); // Enter on a focused bar button presses it (the user, 2026-12-16)
        await AppDriver.WaitAsync(
            () => ((TogglePattern)app.Get("FindCaseToggle").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.Off,
            Short,
            "Enter on Aa presses it");
        Assert.AreEqual("1 of 2", app.Text("FindResult"), "Enter on a button does not step the find");
        await app.KeyAsync(0x1B);
        await AppDriver.WaitAsync(() => !app.IsShown("FindField"), Short, "Escape from Aa closes the find bar");
        await AppDriver.WaitAsync(() => app.FocusedHwnd() == page.Hwnd, Short, "the terminal's keyboard");
    }

    [TestMethod]
    public async Task Old_logs_are_removed_at_start()
    {
        string logs = Path.Combine(_directory, "logs");
        Directory.CreateDirectory(logs);
        string oldApp = Path.Combine(logs, "old-app.log");
        string oldOther = Path.Combine(logs, "old-other.log");
        File.WriteAllText(oldApp, "== sshtest@127.0.0.1:2222 · started 2020-01-01 00:00:00 ==\nold\n");
        File.WriteAllText(oldOther, "hello\n");
        DateTime tenDaysAgo = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(oldApp, tenDaysAgo);
        File.SetLastWriteTimeUtc(oldOther, tenDaysAgo);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new { logFolder = logs, logKeepDays = 7 }));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => !File.Exists(oldApp), TimeSpan.FromSeconds(10), "the old app log is removed at start");
        Assert.IsTrue(File.Exists(oldOther), "a file the app did not write stays");
    }

    [TestMethod]
    public async Task A_session_logs_its_output_to_a_file()
    {
        string logs = Path.Combine(_directory, "logs");
        File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
        {
            logFolder = logs,
            logTimestamps = false,
        }));
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 4,
            folders = Array.Empty<string>(),
            sessions = new object[]
            {
                new { name = "logged", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color", log = true },
                new { name = "plain", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "key", keyPath = Out("client_ed25519"), terminal = "xterm-256color" },
            },
        }));

        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("logged");
        // The word follows once the file is open, a moment after "connected".
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "the logged tab connects, the log on its status line");
        StringAssert.Contains(app.Get("StatusLine").Current.HelpText, " · logging to ", "the path is in the tooltip");

        string[] files = Directory.GetFiles(logs, "logged-*.log");
        Assert.AreEqual(1, files.Length, "one log for the tab");
        string[] first = ReadLog(files[0]).Split('\n');
        StringAssert.StartsWith(first[0], "== sshtest@", "the header names the login");
        StringAssert.EndsWith(first[0], " ==", "the header's end");

        Term page = await app.ActiveTerminalAsync();
        await page.RunAsync("PS1='$ '; clear");
        await page.RunAsync("printf 'log-%s\\n' $((6*7)); printf '\\033[31mred\\033[0m\\n'");
        await page.WaitForAsync("log-42");

        // Output that keeps coming reaches the file every second (vetting I-2):
        // 20 lines, 4 a second, so the loop runs 5 s.
        await page.RunAsync("for i in $(seq 1 20); do echo tick-$i; sleep 0.25; done");
        await page.WaitForAsync("tick-4");
        await AppDriver.WaitAsync(() => ReadLog(files[0]).Contains("tick-4", StringComparison.Ordinal), TimeSpan.FromMilliseconds(2500), "the log reaches the disk while output keeps coming");
        Assert.IsFalse(page.Text().Contains("tick-20", StringComparison.Ordinal), "the output was still coming when the file had it");
        await page.WaitForAsync("tick-20");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement logItem = await app.WaitMenuItemAsync("Log to File", Short);
        Assert.AreEqual(
            ToggleState.On,
            ((TogglePattern)logItem.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState,
            "a running log shows as checked");
        AppDriver.Click(logItem);
        await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging stops");

        string text = ReadLog(files[0]);
        string[] lines = text.Split('\n');
        Assert.IsTrue(lines.Any(line => line.TrimEnd() == "log-42"), "the output is in the file");
        Assert.IsTrue(lines.Any(line => line.TrimEnd() == "red"), "the coloured line is plain text");
        Assert.IsFalse(text.Contains('\u001b'), "no escape survives into the file");
        Assert.IsTrue(
            lines.Last(line => line.Length > 0).StartsWith("== stopped ", StringComparison.Ordinal),
            $"the stop line ends the file; last line '{lines.Last(line => line.Length > 0)}', {lines.Length} lines");

        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement stoppedItem = await app.WaitMenuItemAsync("Log to File", Short);
        Assert.AreEqual(
            ToggleState.Off,
            ((TogglePattern)stoppedItem.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState,
            "a stopped log shows as unchecked");
        AppDriver.Click(stoppedItem);
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging starts again");
        await page.RunAsync("echo again-$((2*3))");
        await page.WaitForAsync("again-6");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Log to File", Short));
        await AppDriver.WaitAsync(() => !app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging stops again");

        string[] all = Directory.GetFiles(logs, "logged-*.log");
        Assert.AreEqual(2, all.Length, "a second file for the second log");
        Assert.IsTrue(all.Any(file => ReadLog(file).Contains("again-6", StringComparison.Ordinal)), "the second log has its output");

        await app.OpenSavedInNewTabAsync("plain");
        await AppDriver.WaitAsync(
            () => app.Pills().Length == 2 && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
            Short,
            "the plain tab connects");
        Assert.IsFalse(app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), "a session without log does not log");
        Assert.IsFalse(Directory.GetFiles(logs, "plain-*.log").Length > 0, "no file for the plain session");

        await app.OpenContextMenuAsync(app.Pills()[^1]);
        AppDriver.Click(await app.WaitMenuItemAsync("Edit Session…", Short));
        await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is not null, Short, "the form from Edit Session");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "LogCheck"), "the form's log box is unticked");
        app.SelectCombo("ProtocolCombo", "rdp");
        await AppDriver.WaitAsync(() => !app.IsShown("LogCheck"), Short, "no log box for rdp");

        // Logoff closes like a confirmed close (vetting B-1): the running log
        // gets its stop line and the window is saved, instead of the close
        // being cancelled and every tab left running.
        app.Invoke("CancelDialogButton");
        await AppDriver.WaitAsync(() => !app.IsShown("ConnectDialog"), Short, "the edit form closed");
        AppDriver.Click(app.Pills()[0]);
        await AppDriver.WaitAsync(() => app.Pills()[0].Current.ItemStatus.StartsWith("on", StringComparison.Ordinal), Short, "the logged tab is active");
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AppDriver.Click(await app.WaitMenuItemAsync("Log to File", Short));
        await AppDriver.WaitAsync(() => app.Text("StatusLine").Contains(" · logging", StringComparison.Ordinal), Short, "logging on before logoff");
        await page.RunAsync("echo bye-$((3*3))");
        await page.WaitForAsync("bye-9");
        // No window file before the logoff, so one after it is the logoff's
        // save. A time comparison failed by 1 ms on a file written after the
        // logoff: Windows stamps files from a coarser clock (nightly 708).
        string windowPath = Path.Combine(_directory, "window.json");
        File.Delete(windowPath);
        await app.EndWindowsSessionAsync();

        // The tab's log is closed before the process ends: its tail and the
        // stopped line, exactly as SessionLog writes it, end the file (vetting R45-1).
        string lastLog = Directory.GetFiles(logs, "logged-*.log")
            .OrderByDescending(File.GetLastWriteTime)
            .Select(ReadLog)
            .First();
        string lastLine = lastLog.Split('\n').Last(line => line.Length > 0);
        StringAssert.Matches(lastLine, new Regex(@"^== stopped \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} ==$"), "logoff wrote the log's stop line: " + lastLine);
        Assert.IsTrue(lastLog.EndsWith(lastLine + "\n", StringComparison.Ordinal), "the stop line and its newline end the file");
        Assert.IsTrue(lastLog.Split('\n').Any(line => line.TrimEnd() == "bye-9"), "the output just before logoff is in the file");
        string saveTrace = string.Join(" | ", (File.Exists(app.KeyTracePath) ? File.ReadAllLines(app.KeyTracePath) : []).Where(line => line.Contains(" window-save", StringComparison.Ordinal)));
        Assert.IsTrue(File.Exists(windowPath), $"logoff saved the window (trace: {saveTrace})");

        // The app keeps the file open with write access; a reader must share it.
        static string ReadLog(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    [TestMethod]
    public async Task Fonts_follow_the_settings_the_session_and_ctrl_wheel()
    {
        await using AppDriver app = await StartAsync();

        async Task<int> ColumnsAsync(string marker)
        {
            Term term = await app.ActiveTerminalAsync();
            await term.RunAsync($"echo {marker}-$(tput cols)");
            await AppDriver.WaitAsync(
                () => System.Text.RegularExpressions.Regex.IsMatch(term.Text(), $@"{marker}-\d+"), Short, marker);
            return int.Parse(System.Text.RegularExpressions.Regex.Match(term.Text(), $@"{marker}-(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        }

        StringAssert.StartsWith(await app.ConnectAsync(Modern, Password), "connected");
        int atDefault = await ColumnsAsync("first");

        // A new default terminal size reaches the connected tab at once.
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("TerminalFontSizeField"), Short, "the settings card");
        Assert.AreEqual("10", app.Value("TerminalFontSizeField"));
        app.SetValue("TerminalFontSizeField", "99");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "font size must be 6–36", Short, "a refused size");
        Assert.IsFalse(File.Exists(app.SettingsPath), "nothing saved");
        app.SetValue("TerminalFontSizeField", "14");
        app.SelectCombo("InterfaceFontCombo", "Consolas");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.AreEqual(14, document.RootElement.GetProperty("terminalFontSize").GetInt32());
            Assert.AreEqual("Consolas", document.RootElement.GetProperty("interfaceFont").GetString());
        }

        // The interface font is applied in place (the Mono resource is dynamic).
        var text = (TextPattern)app.Get("TerminalFontSizeField").GetCurrentPattern(TextPattern.Pattern);
        // UIA reports the family with Theme.xaml's fallbacks: "Consolas, Consolas, Courier New".
        StringAssert.StartsWith((string)text.DocumentRange.GetAttributeValue(TextPattern.FontNameAttribute), "Consolas,");

        // Apply itself redraws the open terminal at the new size, before the
        // card closes: fewer columns at 14 pt than at 10 pt.
        await AppDriver.WaitAsync(() => Grid(app).Columns < atDefault, Short, "the terminal at 14 pt while the card is open");

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("TerminalFontSizeField"), Short, "back to the tab");
        int atFourteen = await ColumnsAsync("second");
        Assert.IsTrue(atFourteen < atDefault, $"14 pt has fewer columns than 10 pt: {atFourteen} vs {atDefault}");

        // A plain wheel scrolls; only Ctrl+wheel zooms.
        Term term = await app.ActiveTerminalAsync();
        (int start, _) = Grid(app);
        await term.WheelAsync(up: true, ctrl: false);
        await AppDriver.PauseAsync(300);
        Assert.AreEqual(start, Grid(app).Columns, "a wheel without Ctrl leaves the font alone");

        await term.WheelAsync(up: true, ctrl: true);
        await AppDriver.WaitAsync(() => Grid(app).Columns < start, Short, "a bigger font");
        int bigger = Grid(app).Columns;

        await term.WheelAsync(up: false, ctrl: true);
        await term.WheelAsync(up: false, ctrl: true);
        await AppDriver.WaitAsync(() => Grid(app).Columns > start, Short, "a smaller font");

        // The server is told the new grid.
        (int cols, int rows) = Grid(app);
        await term.RunAsync("echo zoom-$(stty size | tr ' ' x)");
        await term.WaitForAsync($"zoom-{rows}x{cols}");
        Assert.IsTrue(bigger < start && start < cols, $"columns {bigger} < {start} < {cols}");

        // A session's own size wins over the default, and is saved with it.
        await app.ExitAsync();
        await AppDriver.WaitAsync(() => app.IsShown("StatusEditSession"), Short, "the ended tab links");
        app.Invoke("StatusEditSession");
        await AppDriver.WaitAsync(() => app.IsShown("FontSizeField"), Short, "the connect screen");
        app.SetValue("FontSizeField", "8");
        StringAssert.StartsWith(await app.ConnectAsync(Modern, Password), "connected");
        int atEight = await ColumnsAsync("third");
        Assert.IsTrue(atEight > atDefault, $"8 pt has more columns than 10 pt: {atEight} vs {atDefault}");
    }

    /// <summary>
    /// The arrow keys and the navigation cluster are the shell's too. Left to
    /// WPF, Up was focus navigation and moved the focus to the header's
    /// Settings. The page's shell has <c>PS1='$ '</c>.
    /// </summary>
    internal static async Task ArrowKeysReachTheShellAsync(AppDriver app, Term page)
    {
        (int Vk, int Scan)[] keys = [(0x26, 0x48), (0x28, 0x50), (0x27, 0x4D), (0x25, 0x4B), (0x24, 0x47), (0x23, 0x4F), (0x21, 0x49), (0x22, 0x51)];
        await page.RunAsync("read -rsn26 k; printf 'keys:%q\\n' \"$k\"");
        foreach ((int vk, int scan) in keys)
        {
            await page.KeyAsync(vk, scan, extended: true);
        }

        await page.WaitForAsync(@"keys:$'\E[A\E[B\E[C\E[D\E[H\E[F\E[5~\E[6~'");
        Assert.AreEqual(page.Hwnd, app.FocusedHwnd(), "an arrow key moved the focus out of the terminal");

        // The control's own encoding is kept: application cursor mode sends ESC O A.
        // The key waits for app-5, printed after the mode switch: sent before
        // the terminal has seen \e[?1h, it would still go out as ESC [ A (a race
        // a slower machine lost, 2026-11-28).
        await page.RunAsync("printf '\\e[?1h'; echo app-$((2+3)); read -rsn3 k; printf '\\e[?1l'; printf 'app:%q\\n' \"$k\"");
        await page.WaitForAsync("\napp-5");
        await page.KeyAsync(0x26, 0x48, extended: true);
        await page.WaitForAsync(@"app:$'\EOA'");

        // And what the user does: Up brings back the last command.
        await page.RunAsync("echo hist-$((6*7))");
        await page.WaitForAsync("\nhist-42");
        await page.KeyAsync(0x26, 0x48, extended: true);
        await page.EnterAsync();
        await AppDriver.WaitAsync(() => page.Text().Split('\n').Count(line => line == "hist-42") == 2, TimeSpan.FromSeconds(10), "Up and Enter ran the command again");
        Assert.AreEqual(page.Hwnd, app.FocusedHwnd(), "the focus is still in the terminal");
    }

    private static int OldestNumber(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            if (int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                return value;
            }
        }

        return -1;
    }

    [TestMethod]
    public async Task A_flood_stays_bounded_and_ctrl_c_is_prompt()
    {
        string echoes = Path.Combine(_directory, "echo.txt");
        (AppDriver app, Term page) = await ConnectedAsync(new Dictionary<string, string> { ["SSH_ECHO_TRACE"] = echoes });
        await using (app)
        {
            // A key's echo, sent to parsed: a timer or a queue on the output path would show here first. The limits here
            // are wide, for a test server on a slow Wi-Fi.
            await AppDriver.PauseAsync(300);
            File.Delete(echoes);
            for (int i = 0; i < 30; i++)
            {
                await page.TypeAsync("e");
                await AppDriver.PauseAsync(40);
            }

            double[] times = [.. File.ReadAllLines(echoes).Select(line => double.Parse(line, CultureInfo.InvariantCulture)).Order()];
            Note($"echo: {times.Length} keys, median {times[times.Length / 2]:0.00} ms, slowest {times[^1]:0.00} ms");
            await page.TypeAsync("\u0015");
            Assert.IsTrue(times.Length >= 25, $"only {times.Length} echoes traced");
            Assert.IsTrue(times[times.Length / 2] < 10, $"a key's echo took {times[times.Length / 2]:0.0} ms (median)");

            double baseline = app.WorkingSetMb();

            // 50 MB of base64 through the terminal.
            var watch = Stopwatch.StartNew();
            double peak = baseline;
            long slowestUi = 0;
            await page.RunAsync("head -c 37500000 /dev/urandom | base64 -w 200; echo big-$((11+11))");
            while (!await page.ContainsAsync("big-22") && watch.Elapsed < TimeSpan.FromMinutes(3))
            {
                var ui = Stopwatch.StartNew();
                _ = app.Text("StatusLine");
                slowestUi = Math.Max(slowestUi, ui.ElapsedMilliseconds);
                peak = Math.Max(peak, app.WorkingSetMb());
                await AppDriver.PauseAsync(500);
            }

            Assert.IsTrue(await page.ContainsAsync("big-22"), "50 MB did not finish in 3 minutes");
            double took = watch.Elapsed.TotalSeconds;
            Note($"50 MB: {took:0.0} s, working set {baseline:0} → peak {peak:0} MB, slowest UIA read {slowestUi} ms");
            Assert.IsTrue(took < 20, $"50 MB took {took:0.0} s");
            Assert.IsTrue(slowestUi < 1000, $"UI stalled for {slowestUi} ms");

            // Nothing dropped: numbered lines streamed at full speed must reach
            // the terminal complete and in order (the last 9 000 still fit in
            // the 10 000-line scrollback).
            await page.RunAsync("seq 1 250000; echo seq-$((13+13))");
            await page.WaitForAsync("\nseq-26", TimeSpan.FromSeconds(60));
            // Every numbered line the scrollback still holds must be there, in
            // order, ending at 250000.
            string[] lines = page.Text().Split('\n');
            int end = Array.FindLastIndex(lines, l => l.TrimEnd() == "seq-26");
            int held = 0;
            while (end - held - 1 >= 0 && lines[end - held - 1].TrimEnd() == (250000 - held).ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                held++;
            }

            Note($"numbered lines found in order before seq-26: {held}");
            Assert.IsTrue(held >= 1000, $"only {held} of the last lines arrived complete and in order");
            Assert.IsTrue(end - held - 1 < 0 || !int.TryParse(lines[end - held - 1].TrimEnd(), out _), "a numbered line is missing or out of order");

            // An endless flood: memory must level off, and Ctrl+C must land fast.
            // Sampled at 2 s and 6 s (it was 3 s and 10 s; the working set is
            // already level at 3 s, 243 then 239 MB in nightly 565).
            await page.RunAsync("yes flood-line-with-some-width-to-it");
            await AppDriver.PauseAsync(2000);
            double early = app.WorkingSetMb();
            await AppDriver.PauseAsync(4000);
            double late = app.WorkingSetMb();
            watch.Restart();
            await page.CtrlAsync('c');
            await page.RunAsync("echo stop-$((10+10))");
            await page.WaitForAsync("stop-20", TimeSpan.FromSeconds(30));
            Note($"yes: working set {early:0} MB at 2 s, {late:0} MB at 6 s; Ctrl+C → prompt in {watch.ElapsedMilliseconds} ms");
            Assert.IsTrue(late - early < 30, $"memory grew {late - early:0} MB in 4 s of `yes`");
            Assert.IsTrue(watch.ElapsedMilliseconds < 1000, $"Ctrl+C took {watch.ElapsedMilliseconds} ms to show");
        }
    }
}
