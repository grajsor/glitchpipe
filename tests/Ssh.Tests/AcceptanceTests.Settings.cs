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

// The window tests: the Settings page and the themes.
public sealed partial class AcceptanceTests
{
    [TestMethod]
    public async Task The_viewer_setting_opens_a_program()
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
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "viewer": "C:\\Tools\\look.exe" }""");
        string local = Path.Combine(_directory, "files", "target");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "run.bat"), "echo view");
        string seam = Path.Combine(_directory, "viewer-seam.txt");
        string view = Path.Combine(_directory, "view");
        await using AppDriver app = await StartAsync(new Dictionary<string, string>
        {
            ["SSH_OPEN_EDITOR"] = seam,
            ["SSH_VIEW_DIR"] = view,
        });
        await app.OpenSavedAsync("modern");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the tab connects");
        Term page = await app.ActiveTerminalAsync();
        string remote = $"/tmp/acc-vset-{Guid.NewGuid():N}";
        await page.RunAsync($"mkdir -p '{remote}' && printf view-me > '{remote}/note.txt' && printf x > '{remote}/bad\\name.txt'");
        try
        {
            await OpenFilesTabAsync(app);
            await NavigateAsync(app, "RemotePath", remote, "note.txt");
            SelectRow(app, "RemoteFiles", "note.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => File.Exists(seam) && OpenedLines(seam).Length == 1, TimeSpan.FromSeconds(10), "the seam's one line");
            string[] line = OpenedLines(seam)[0].Split('\t');
            Assert.AreEqual(@"C:\Tools\look.exe", line[0], "the program from Settings");
            StringAssert.StartsWith(line[1], view, "the copy lives under the view folder");
            StringAssert.EndsWith(line[1], "\\note.txt", "and is named for the file");
            Assert.AreEqual("view-me", File.ReadAllText(line[1]), "the bytes that were viewed");
            Assert.AreEqual("viewing note.txt in look.exe", app.Text("StatusLine"), "the viewer's line");
            Assert.IsFalse(app.IsShown("ViewerText"), "the app's own viewer is not opened");

            await NavigateAsync(app, "LocalPath", local, "run.bat");
            SelectRow(app, "LocalFiles", "run.bat");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => OpenedLines(seam).Length == 2, TimeSpan.FromSeconds(10), "the seam's second line");
            string[] second = OpenedLines(seam)[1].Split('\t');
            Assert.AreEqual(@"C:\Tools\look.exe", second[0], "the same program");
            Assert.AreEqual(Path.Combine(local, "run.bat"), second[1], "a file here is handed over where it is, never run");
            Assert.IsFalse(app.IsShown("ViewerText"), "still no internal viewer");

            Term console = await app.FilesTerminalAsync();
            console.Element.SetFocus();
            await AppDriver.WaitAsync(() => console.Element.Current.HasKeyboardFocus, Short, "the command line has the keyboard");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => OpenedLines(seam).Length == 3, TimeSpan.FromSeconds(10), "one F3, one start");
            await AppDriver.PauseAsync(500);
            Assert.AreEqual(3, OpenedLines(seam).Length, "one F3 starts the viewer once");

            await WaitRowAsync(app, "RemoteFiles", "bad\\name.txt");
            SelectRow(app, "RemoteFiles", "bad\\name.txt");
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("bad\\name.txt: ", StringComparison.Ordinal), Short, "the unholdable name says so");
            await AppDriver.PauseAsync(500);
            Assert.AreEqual(3, OpenedLines(seam).Length, "the refused name starts nothing");
            Assert.AreEqual(0, Directory.GetFiles(view, "name.txt", SearchOption.AllDirectories).Length, "nothing was written outside the view folder's own names");

        }

        finally
        {
            await RemoveOnFixtureAsync(remote);
        }
    }

    [TestMethod]
    public async Task Settings_keeps_its_actions_and_is_one_dialog()
    {
        // Part 1: Settings_card_keeps_its_actions_in_view
        await using AppDriver app = await StartAsync();
        app.Resize(900, 520);
        await AppDriver.PauseAsync(ResizeDebounceMs + 100);
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");
        app.Invoke("SettingsPageTerminal");
        await AppDriver.WaitAsync(() => app.IsShown("WordDelimitersField"), Short, "the Terminal page");

        // The page is taller than the content area at the minimum window: it
        // scrolls under the rule, and the action row stays on screen.
        Assert.IsFalse(app.Get("ApplySettingsButton").Current.IsOffscreen, "Apply at 900 × 520");
        Assert.IsFalse(app.Get("CancelSettingsButton").Current.IsOffscreen, "Cancel at 900 × 520");
        Assert.IsFalse(app.Get("WordDelimitersField").Current.IsOffscreen, "the first field");

        AutomationElement scroll = app.Get("FormScroll");
        var pattern = (ScrollPattern)scroll.GetCurrentPattern(ScrollPattern.Pattern);
        Assert.IsTrue(pattern.Current.VerticallyScrollable, "the form scrolls at 900 × 520");
        Assert.IsTrue(pattern.Current.VerticalScrollPercent < 100, "the form starts at the top");
        pattern.SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(
            () => pattern.Current.VerticalScrollPercent >= 99,
            Short,
            "the form scrolled to the bottom");
        Assert.IsFalse(app.Get("ApplySettingsButton").Current.IsOffscreen, "Apply after scrolling");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "the saved message");
        Assert.IsFalse(app.Get("SettingsMessage").Current.IsOffscreen, "the message row at 900 × 520");

        // The saved message has a row of its own: outside the scrolled form,
        // and above the action row.
        Rect message = app.Get("SettingsMessage").Current.BoundingRectangle;
        Rect form = app.Get("FormScroll").Current.BoundingRectangle;
        Rect apply = app.Get("ApplySettingsButton").Current.BoundingRectangle;
        // Every field is inside the scrolled form, which clips them: a field's
        // own bounds go on below it when it is scrolled out of view.
        Assert.IsFalse(
            message.IntersectsWith(form),
            $"the saved message {message} overlaps the form {form} (Apply is {apply})");
        // SCREENS.md 7.5: the message line sits above the action row, under the rule.
        Assert.IsTrue(
            message.Bottom <= apply.Top,
            $"the saved message {message} is not above the action row (Apply is {apply})");

        // A short page does not scroll through the tallest page's room (PLAN.md 5;
        // the user, 2026-12-13: at a small window Files and Commands scrolled off).
        // Each wait is on a state that is false on the Terminal page before the switch.
        app.Invoke("SettingsPageFiles");
        await AppDriver.WaitAsync(
            () => app.IsShown("EditorField") && !pattern.Current.VerticallyScrollable,
            Short,
            "the Files page, which does not scroll at 900 × 520");
        app.Invoke("SettingsPageTerminal");
        await AppDriver.WaitAsync(() => pattern.Current.VerticallyScrollable, Short, "the Terminal page scrolls again");

        // Another page is shown from its top, not at the last page's offset (the
        // user, 2026-12-13). Connections is taller than the area here too.
        pattern.SetScrollPercent(ScrollPattern.NoScroll, 100);
        await AppDriver.WaitAsync(() => pattern.Current.VerticalScrollPercent >= 99, Short, "Terminal scrolled to its bottom");
        app.Invoke("SettingsPageConnections");
        await AppDriver.WaitAsync(
            () => app.IsShown("KeepAliveDefaultField") && pattern.Current.VerticallyScrollable && pattern.Current.VerticalScrollPercent <= 0.5,
            Short,
            "the Connections page, shown from its top");
        app.Invoke("SettingsPageCommands");
        await AppDriver.WaitAsync(
            () => app.IsShown("SettingsCommands") && !pattern.Current.VerticallyScrollable,
            Short,
            "the Commands page, which does not scroll at 900 × 520");

        // Part 2: Settings_is_one_dialog_for_every_window
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the settings card closed");
        File.Delete(Path.Combine(_directory, "rdp_known_hosts"));
        TryDelete(Path.Combine(_directory, "keys"));
        AppDriver.DeleteCredentials(app.CredentialPrefix);
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), TwoSessions("a", "b"));
        await app.OpenSavedAsync("a");  // wait connected and app.PillNames()[0] == "a tab"
        await AppDriver.WaitAsync(() => app.PillNames().FirstOrDefault() == "a tab" && app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a connects");
        IntPtr[] before = app.AppWindowHandles();
        await app.ChordAsync(0x4E, ctrl: true, shift: true);
        AppDriver second = await app.WaitNewAppWindowAsync(before, "a second window");
        await second.OpenSavedAsync("b");  // wait connected and second.PillNames()[0] == "b tab"
        await AppDriver.WaitAsync(() => second.PillNames().FirstOrDefault() == "b tab" && second.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "b connects in the second window");
        await app.OpenSettingsAsync();
        _ = await TabMenuAsync(second);
        AppDriver.Click(await second.WaitMenuItemAsync("Settings…", Short));
        await AppDriver.WaitAsync(
            () => app.TopLevelWithId("SettingsDialog") is [var only] && AppDriver.OwnerOf(new IntPtr(only.Current.NativeWindowHandle)) == second.MainWindowHandle,
            Short, "Settings from the second window brings the one dialog to it");
        Assert.IsTrue(app.Window.Current.IsEnabled, "the first window takes input again");
        Assert.IsFalse(second.Window.Current.IsEnabled, "the second window is under the dialog");
        second.SelectCombo("TabTitleCombo", "user@name");
        second.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => second.Text("SettingsMessage") == "saved", Short, "settings saved");
        await second.EscapeAsync();
        await AppDriver.WaitAsync(() => !second.IsShown("SettingsCard"), Short, "Escape closes the moved dialog");
        await AppDriver.WaitAsync(() => app.PillNames()[0] == "sshtest@a tab", Short, "a Save reaches the first window's tabs");
        await AppDriver.WaitAsync(() => second.PillNames()[0] == "sshtest@b tab", Short, "and the second window's");

        // Shown in one window, opened at a page from the other: the moved dialog shows that page.
        await app.OpenSettingsAsync();
        Assert.IsFalse(((SelectionItemPattern)app.Get("SettingsPageCommands").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected, "precondition: Settings opens on another page");
        _ = await TabMenuAsync(second);
        ((ExpandCollapsePattern)(await second.WaitMenuItemAsync("Send Command", Short)).GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        AppDriver.Click(await second.WaitMenuItemAsync("Edit Commands…", Short));
        await AppDriver.WaitAsync(
            () => app.TopLevelWithId("SettingsDialog") is [var moved] && AppDriver.OwnerOf(new IntPtr(moved.Current.NativeWindowHandle)) == second.MainWindowHandle &&
                ((SelectionItemPattern)second.Get("SettingsPageCommands").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
            Short, "Edit Commands from the second window brings the dialog there on the Commands page");
    }

    [TestCategory("Release")]
    [TestMethod]
    public async Task Settings_ok_apply_cancel_and_defaults()
    {
        await using AppDriver app = await StartAsync();
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("SettingsCard"), Short, "the settings card");

        // OK saves and closes.
        app.SetValue("ClickDriftField", "40");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after OK");
        Assert.AreEqual(40, SavedClickDrift(app), "OK saved the click drift");

        // Escape with a drop-down open closes the drop-down, not Settings, and
        // keeps the unsaved edit (vetting J-1).
        await app.OpenSettingsAsync();
        app.SetValue("ClickDriftField", "41");
        app.Invoke("SettingsPageAppearance");
        await AppDriver.WaitAsync(() => app.Find("ColorSchemeCombo") is not null, Short, "the appearance page");
        AutomationElement scheme = app.Get("ColorSchemeCombo");
        ((ExpandCollapsePattern)scheme.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        await AppDriver.WaitAsync(
            () => app.Find("ColorSchemeCombo") is { } open &&
                ((ExpandCollapsePattern)open.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState == ExpandCollapseState.Expanded,
            Short,
            "the scheme drop-down is open");
        await app.ChordAsync(0x1B);
        await AppDriver.WaitAsync(
            () =>
            {
                if (app.Find("ColorSchemeCombo") is not { } combo)
                {
                    return true; // the dialog went: the assertion below says so
                }

                return ((ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState == ExpandCollapseState.Collapsed;
            },
            Short,
            "the Escape closes the drop-down");
        Assert.IsTrue(app.IsShown("SettingsCard"), "Escape closed the drop-down, not Settings");
        Assert.AreEqual("41", app.Value("ClickDriftField"), "the unsaved edit is kept");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after the drop-down leg");

        // Defaults fills the built-in values but writes nothing; Cancel closes
        // without saving, so the saved 40 is untouched.
        await app.OpenSettingsAsync();
        app.SetValue("BellToneField", "440");
        app.SetValue("BellLengthField", "300");
        app.Invoke("DefaultsSettingsButton");
        Assert.AreEqual("5", app.Value("ClickDriftField"), "Defaults fills the built-in click drift");
        Assert.AreEqual("800", app.Value("BellToneField"), "Defaults fills the built-in tone");
        Assert.AreEqual("120", app.Value("BellLengthField"), "and its length");
        Assert.AreEqual(string.Empty, app.Value("LogFolderField"), "Defaults empties the log folder");
        Assert.AreEqual(ToggleState.Off, ToggleOf(app, "LogTimestampsCheck"), "Defaults unticks timestamps");
        Assert.AreEqual(40, SavedClickDrift(app), "Defaults writes nothing");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after Cancel");
        Assert.AreEqual(40, SavedClickDrift(app), "Cancel writes nothing");

        // The window is reused now: a reopen fills the saved values again, so
        // the 5 that Defaults filled before Cancel never shows.
        await app.OpenSettingsAsync();
        Assert.AreEqual("40", app.Value("ClickDriftField"), "a reopened Settings shows the saved click drift, not the cancelled edit");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after the reopen");

        // A refused tone keeps the card open, switches to Terminal and focuses the field.
        await app.OpenSettingsAsync();
        // Play refuses a bad length as Save would: the message and the field.
        app.SetValue("BellLengthField", "5");
        app.SetValue("BellToneField", "800");
        Assert.IsFalse(app.Get("BellLengthField").Current.HasKeyboardFocus, "the length isn't focused before Play");
        app.Invoke("PlayBellToneButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "bell length must be 20–1000 ms", Short, "Play refuses a bad length");
        await app.WaitFocusAsync("BellLengthField", "Play's refusal focuses the length");
        app.SetValue("BellLengthField", "120");
        app.SetValue("BellToneField", "99");
        app.Invoke("SettingsPageAppearance");
        Assert.IsFalse(app.IsShown("BellToneField"), "the tone is on the Terminal page");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "bell tone must be 200–4000 Hz", Short, "the tone's refusal");
        await app.WaitFocusAsync("BellToneField", "a refused tone selects its page and its field");
        app.SetValue("BellToneField", "800");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the tone's card closes");

        // A refused value keeps the card open, with its message and the field.
        await app.OpenSettingsAsync();
        app.SetValue("TerminalFontSizeField", "99");
        app.Invoke("OkSettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "font size must be 6–36", Short, "the refusal");
        Assert.IsTrue(app.IsShown("SettingsCard"), "a refused OK leaves the card open");

        // Apply saves and stays open; Escape then closes.
        app.SetValue("TerminalFontSizeField", "10");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
        Assert.IsTrue(app.IsShown("SettingsCard"), "Apply leaves the card open");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "Escape closes the card");

        // Reopened after a close: the last open's message is cleared and the
        // saved values are filled again.
        await app.OpenSettingsAsync();
        Assert.AreEqual(string.Empty, app.Text("SettingsMessage"), "no message from the last open is left");
        Assert.AreEqual("10", app.Value("TerminalFontSizeField"), "the saved font size is filled again");
        app.Invoke("CancelSettingsButton");
        await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), Short, "the card to close after the second reopen");

        static int SavedClickDrift(AppDriver app)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath));
            return document.RootElement.GetProperty("clickDriftPixels").GetInt32();
        }
    }

    [TestMethod]
    public async Task A_settings_write_failure_keeps_the_offer_and_the_app()
    {
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("pw", "sshtest", "password"));
        string blocked = Path.Combine(_directory, "settings-blocked");
        Directory.CreateDirectory(blocked);
        await using AppDriver app = await StartAsync(new Dictionary<string, string> { ["SSH_SETTINGS"] = blocked });
        await app.OpenSavedAsync("pw");
        Term term = await app.ActiveTerminalAsync();
        await term.WaitForAsync("Password:", Short);
        await term.TypeAsync(Password);
        await term.EnterAsync();
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the login");
        await AppDriver.WaitAsync(() => app.IsShown("SaveOfferSave"), Short, "the save offer");

        app.Get("SaveOfferNever").SetFocus();
        app.Invoke("SaveOfferNever");
        await AppDriver.WaitAsync(
            () => app.Text("StatusLine").Contains("settings could not be saved", StringComparison.Ordinal),
            Short,
            "the failed settings write is reported");
        Assert.IsFalse(app.HasExited, "the app is still up after the failed write");
        Assert.IsTrue(app.IsShown("SaveOfferSave"), "the offer stays because nothing was stored");
    }

    [TestMethod]
    public async Task Context_menus_use_the_theme_and_name_their_shortcuts()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");

        IntPtr[] before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.DrawerSessionRow("a")!);
        AutomationElement edit = await app.WaitMenuItemAsync("Edit…", Short);
        AutomationElement delete = await app.WaitMenuItemAsync("Delete", Short);
        Assert.AreEqual("F2", edit.Current.AcceleratorKey, "the row menu names Edit's shortcut");
        Assert.AreEqual("Delete", delete.Current.AcceleratorKey, "the row menu names Delete's shortcut");

        IntPtr menu = await NewWindowAsync(app, before, "the row menu");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "Escape closes the row menu");

        // The window theme setting repaints with no restart (PLAN.md 5): a
        // menu opened after Apply has the new shade's Panel.
        await app.OpenSettingsAsync();
        await AppDriver.WaitAsync(() => app.IsShown("WindowColoursCombo"), Short, "the appearance page");
        app.SelectCombo("WindowColoursCombo", "dark blue");
        app.Invoke("ApplySettingsButton");
        await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
        {
            Assert.AreEqual("darkBlue", document.RootElement.GetProperty("windowColours").GetString(), "the shade is saved");
        }

        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.IsShown("WindowColoursCombo"), Short, "Settings closed");
        await app.ShowDrawerAsync();
        before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.DrawerSessionRow("a")!);
        _ = await app.WaitMenuItemAsync("Edit…", Short);
        menu = await NewWindowAsync(app, before, "the row menu again");
        // A new window may not have painted yet: read until its top edge has.
        (int width, _, IReadOnlyList<string> pixels) = await PixelsAsync(
            () => AppDriver.WindowPixels(menu),
            shot => shot.Pixels[shot.Width / 2] == "#3B4457",
            "the menu is painted again");
        Assert.AreEqual("#0D1219", pixels[(2 * width) + (width / 2)], "the menu band is dark blue's Panel, with no restart");
        await app.EscapeAsync();
        await AppDriver.WaitAsync(() => !app.TopLevelWindows().Contains(menu), Short, "Escape closes the row menu again");

        await app.OpenSavedAsync("a");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "a tab for its menu");
        before = app.TopLevelWindows();
        await app.OpenContextMenuAsync(app.Pills()[0]);
        AutomationElement close = await app.WaitMenuItemAsync("Close Tab", Short);
        Assert.AreEqual("Ctrl+Shift+W", close.Current.AcceleratorKey, "the pill menu names Close Tab's shortcut");
        AutomationElement duplicate = await app.WaitMenuItemAsync("Duplicate Tab", Short);
        Assert.AreEqual("Ctrl+Shift+D", duplicate.Current.AcceleratorKey, "the pill menu names Duplicate Tab's shortcut");
        await app.EscapeAsync();
    }

    /// <summary>The window's header, the ≡ menu and the Settings dialog in one theme, read at fixed points.</summary>
    private static async Task AssertLookAsync(AppDriver app, string panel, string btnLine, string line, string what)
    {
        int top = (int)Math.Round(4 * app.Scale());  // inside the 40 DIP header, above the 32 DIP pills
        (int width, _, IReadOnlyList<string> header) = await PixelsAsync(
            () => AppDriver.WindowPixels(app.MainWindowHandle),
            shot => shot.Pixels[(top * shot.Width) + (shot.Width / 2)] == panel,
            $"{what}: the header is painted");
        Assert.AreEqual(panel, header[(top * width) + (width / 2)], $"{what}: the header is Panel");

        (IntPtr menu, _, _) = await TabMenuAsync(app);
        (width, _, IReadOnlyList<string> band) = await PixelsAsync(
            () => AppDriver.WindowPixels(menu),
            shot => shot.Pixels[shot.Width / 2] == btnLine,
            $"{what}: the menu is painted");
        Assert.AreEqual(btnLine, band[width / 2], $"{what}: the menu edge is BtnLine");
        Assert.AreEqual(panel, band[(2 * width) + (width / 2)], $"{what}: the menu band is Panel");
        await CloseTabMenuAsync(app, menu);

        await app.OpenSettingsAsync();
        int caption = (int)Math.Round(10 * app.Scale());  // inside the 36 DIP caption
        (width, _, IReadOnlyList<string> dialog) = await PixelsAsync(
            () => app.ElementPixels(app.Get("SettingsDialog")),
            shot => shot.Pixels[(caption * shot.Width) + (shot.Width / 2)] == panel,
            $"{what}: the dialog is painted");
        Assert.AreEqual(line, dialog[width / 2], $"{what}: the dialog's edge is Line");
        Assert.AreEqual(panel, dialog[(caption * width) + (width / 2)], $"{what}: the dialog's caption is Panel");
    }

    [TestMethod]
    public async Task The_light_theme_paints_the_window_menus_and_settings()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "theme": "light" }""");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");
            await AssertLookAsync(app, "#ECEFF3", "#A7B1BF", "#C9D1DC", "light");
            await AppDriver.WaitAsync(() => app.IsShown("ThemeCombo"), Short, "the theme row");
            Assert.AreEqual("light", app.ComboSelection("ThemeCombo"), "the row shows the setting");
            Assert.IsFalse(app.Get("WindowColoursCombo").Current.IsEnabled, "the dark shade is greyed in light");
            app.SelectCombo("ThemeCombo", "dark");
            await AppDriver.WaitAsync(() => app.Get("WindowColoursCombo").Current.IsEnabled, Short, "the dark shade is back with dark");
            app.Invoke("ApplySettingsButton");
            await AppDriver.WaitAsync(() => app.Text("SettingsMessage") == "saved", Short, "saved");
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(app.SettingsPath)))
            {
                Assert.AreEqual("dark", document.RootElement.GetProperty("theme").GetString(), "the theme is saved");
            }

            int caption = (int)Math.Round(10 * app.Scale());
            (int width, _, IReadOnlyList<string> dialog) = await PixelsAsync(
                () => app.ElementPixels(app.Get("SettingsDialog")),
                shot => shot.Pixels[(caption * shot.Width) + (shot.Width / 2)] == "#141922",
                "the open dialog repaints dark");
            Assert.AreEqual("#262D3A", dialog[width / 2], "the dialog's edge is dark Line, with no restart");
        }

        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "theme": "windows" }""");
        File.WriteAllText(Path.Combine(_directory, "windows-theme.txt"), "light");
        await using (AppDriver app = await StartAsync())
        {
            await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");
            await AssertLookAsync(app, "#ECEFF3", "#A7B1BF", "#C9D1DC", "as Windows, Windows light");

            File.WriteAllText(app.WindowsThemePath, "dark");  // Windows goes dark while the app runs
            int top = (int)Math.Round(4 * app.Scale());
            (int width, _, IReadOnlyList<string> header) = await PixelsAsync(
                () => AppDriver.WindowPixels(app.MainWindowHandle),
                shot => shot.Pixels[(top * shot.Width) + (shot.Width / 2)] == "#141922",
                "as Windows follows Windows going dark");
            Assert.AreEqual("#141922", header[(top * width) + (width / 2)], "the header is dark Panel, with no restart");
        }
    }

    [TestMethod]
    public async Task High_contrast_paints_the_app_in_windows_colours()
    {
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("a", "sshtest", "key", Out("client_ed25519")));
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{ "theme": "light" }""");  // high contrast wins over it
        File.WriteAllText(Path.Combine(_directory, "windows-theme.txt"), "highContrast");
        static string Hex(System.Windows.Media.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        string window = Hex(System.Windows.SystemColors.WindowColor), text = Hex(System.Windows.SystemColors.WindowTextColor);
        await using AppDriver app = await StartAsync();
        await AppDriver.WaitAsync(() => app.DrawerSessionRow("a") is not null, Short, "the session row");
        await AssertLookAsync(app, window, text, text, "high contrast");
        await AppDriver.WaitAsync(() => app.IsShown("ThemeNote"), Short, "the note says why the rows are greyed");
        Assert.AreEqual("high contrast is on in Windows: the app uses its colours", app.Text("ThemeNote"));
        Assert.IsFalse(app.Get("ThemeCombo").Current.IsEnabled, "the theme row is greyed");
        Assert.IsFalse(app.Get("WindowColoursCombo").Current.IsEnabled, "the dark shade is greyed");
        Assert.AreEqual("light", app.ComboSelection("ThemeCombo"), "the setting keeps its value");

        File.WriteAllText(app.WindowsThemePath, "dark");  // high contrast goes off while Settings is open
        await AppDriver.WaitAsync(() => !app.IsShown("ThemeNote"), Short, "the note goes when high contrast goes off");
        Assert.IsTrue(app.Get("ThemeCombo").Current.IsEnabled, "the theme row takes input again");
        Assert.IsFalse(app.Get("WindowColoursCombo").Current.IsEnabled, "the dark shade stays greyed: theme is light");
        int caption = (int)Math.Round(10 * app.Scale());
        (int width, _, IReadOnlyList<string> dialog) = await PixelsAsync(
            () => app.ElementPixels(app.Get("SettingsDialog")),
            shot => shot.Pixels[(caption * shot.Width) + (shot.Width / 2)] == "#ECEFF3",
            "the open dialog repaints in the setting's light");
        Assert.AreEqual("#C9D1DC", dialog[width / 2], "the dialog's edge is light Line");

        File.WriteAllText(app.WindowsThemePath, "highContrast");
        await AppDriver.WaitAsync(() => app.IsShown("ThemeNote"), Short, "the note comes back with high contrast");
        Assert.IsFalse(app.Get("ThemeCombo").Current.IsEnabled, "the theme row is greyed again");
    }
}
