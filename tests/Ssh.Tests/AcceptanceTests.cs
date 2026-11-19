using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// ACCEPTANCE.md, automated: the real exe against the WSL sshd fixture. Windows
/// open on the desktop while these run, so they only run when asked:
/// <c>$env:SSH_ACCEPTANCE=1; dotnet test --filter TestCategory=Acceptance</c>.
/// No OS keystrokes or mouse input are sent; see <see cref="AppDriver"/>.
/// </summary>
[TestClass]
[TestCategory("Acceptance")]
public sealed partial class AcceptanceTests
{
    private const string Modern = "sshtest@127.0.0.1:2222";
    private const string Keyboard = "sshtest@127.0.0.1:2223";
    private const string Legacy = "sshtest@127.0.0.1:2224";

    private static string? recentBackup;
    private string _directory = string.Empty;

    public TestContext TestContext { get; set; } = null!;

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? current = new(AppContext.BaseDirectory);
            while (current is not null && !File.Exists(Path.Combine(current.FullName, "tests", "sshd", "up.sh")))
            {
                current = current.Parent;
            }

            return current?.FullName ?? throw new InvalidOperationException("repository root not found");
        }
    }

    private static string Out(string name) => Path.Combine(RepoRoot, "tests", "sshd", "out", name);

    private static string Password => File.ReadAllText(Out("password")).Trim();

    private static string RecentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "recent.json");

    /// <summary>
    /// The exe under test: <c>SSH_ACCEPTANCE_EXE</c> if set (build.ps1 points
    /// it at the published single-file exe), else the newest Ssh.App.exe
    /// built for this configuration, with or without a runtime identifier.
    /// </summary>
    private static string Exe
    {
        get
        {
            if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } exe)
            {
                return Path.GetFullPath(exe);
            }

            string bin = Path.Combine(RepoRoot, "src", "Ssh.App", "bin",
#if DEBUG
                "Debug");
#else
                "Release");
#endif
            return new DirectoryInfo(bin).EnumerateFiles("Ssh.App.exe", SearchOption.AllDirectories)
                .Where(file => !file.FullName.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName
                ?? throw new InvalidOperationException($"no Ssh.App.exe under {bin}; build first");
        }
    }

    private static string TempRoot => Path.Combine(Path.GetTempPath(), "ssh-acceptance");

    [ClassInitialize]
    public static void ClassInitialize(TestContext context)
    {
        recentBackup = File.Exists(RecentPath) ? File.ReadAllText(RecentPath) : null;
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        if (recentBackup is null)
        {
            // On a machine where the app has never run, %APPDATA%\ssh does not
            // exist and File.Delete of a path below it would throw in cleanup.
            if (File.Exists(RecentPath))
            {
                File.Delete(RecentPath);
            }
        }
        else
        {
            File.WriteAllText(RecentPath, recentBackup);
        }

        // Any profile a test could not delete (WebView2 still exiting) goes now.
        TryDelete(TempRoot);
    }

    /// <summary>
    /// WebView2 child processes hold the profile for a moment after the app
    /// exits; retry for a few seconds rather than leave 10+ MB per test behind.
    /// </summary>
    private static void TryDelete(string directory)
    {
        for (int attempt = 0; attempt < 20 && Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
    }

    [TestInitialize]
    public void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE") != "1")
        {
            Assert.Inconclusive("set SSH_ACCEPTANCE=1 to run the acceptance tests (they open windows)");
        }

        if (!File.Exists(Out("password")) || !Fixture("up.sh").Contains("fixture is up", StringComparison.Ordinal))
        {
            Assert.Inconclusive("the WSL sshd fixture could not be started");
        }

        _directory = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (_directory.Length > 0)
        {
            TryDelete(_directory);
        }
    }

    private static string Fixture(string script)
    {
        var info = new ProcessStartInfo("wsl.exe", $"-e bash tests/sshd/{script}")
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private Task<AppDriver> StartAsync(IDictionary<string, string>? env = null) => AppDriver.StartAsync(Exe, _directory, env);

    private void Note(string text) => TestContext.WriteLine(text);

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(15);

    // ================================================== connect and auth

    [TestMethod]
    public async Task Host_key_prompt_and_every_key_type()
    {
        await using AppDriver app = await StartAsync();

        // First connection asks, No is the default, No leaves nothing behind.
        app.SetValue("TargetField", Modern);
        app.SelectAuth("key");
        app.SetValue("KeyPathField", Out("client_ed25519"));
        app.Invoke("ConnectButton");
        AutomationElement dialog = await app.WaitDialogAsync(Short);
        string question = AppDriver.DialogText(dialog);
        StringAssert.Contains(question, "first connection to [127.0.0.1]:2222 · ED25519 SHA256:");
        StringAssert.Contains(question, "trust and remember?");
        Assert.IsTrue(AppDriver.DialogButton(dialog, "No").Current.HasKeyboardFocus, "No must be the default button");
        AppDriver.Click(AppDriver.DialogButton(dialog, "No"));
        await AppDriver.WaitAsync(() => app.Text("MessageLine").Contains("was not trusted", StringComparison.Ordinal), Short, "the not-trusted message");
        Assert.AreEqual("host key for [127.0.0.1]:2222 was not trusted", app.Text("MessageLine"));
        Assert.IsFalse(File.Exists(app.KnownHostsPath), "declining must not write known_hosts");

        // Every key type connects; only the first connection asks.
        foreach (string key in new[] { "client_ed25519", "client_ecdsa384", "client_rsa3072" })
        {
            string status = await app.ConnectAsync(Modern, keyPath: Out(key));
            StringAssert.StartsWith(status, "connected · mlkem768x25519-sha256 · chacha20-poly1305@openssh.com · ssh-ed25519 SHA256:");
            StringAssert.Matches(status, new System.Text.RegularExpressions.Regex(@" · \d+×\d+$"));
            Assert.AreEqual("sshtest@127.0.0.1 tab", app.Pills()[0].Current.Name);
            app.Invoke("ConnectButton"); // Disconnect
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnect");
        }

        Assert.AreEqual(1, app.HostKeyPrompts, "a remembered key must not ask again");
        string[] lines = File.ReadAllLines(app.KnownHostsPath);
        Assert.AreEqual(1, lines.Length);
        StringAssert.StartsWith(lines[0], "[127.0.0.1]:2222 ssh-ed25519 ");

        // A new tab to the same host does not ask either.
        app.Invoke("NewTabButton");
        await AppDriver.WaitAsync(() => app.Pills().Length == 2, Short, "a second tab");
        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
        Assert.AreEqual(1, app.HostKeyPrompts);
    }

    [TestMethod]
    public async Task Encrypted_key_asks_for_its_passphrase_in_place()
    {
        await using AppDriver app = await StartAsync();

        _ = await app.ConnectAsync(Modern, keyPath: Out("client_ed25519_enc"), expectConnected: false);
        Assert.AreEqual("key is encrypted — enter passphrase", app.Text("MessageLine"));
        Assert.IsTrue(app.IsShown("PasswordField"), "the passphrase field replaces the key path");
        Assert.IsFalse(app.IsShown("KeyPathField"));

        app.SetValue("PasswordField", "not-the-passphrase");
        _ = await app.PressConnectAsync(expectConnected: false);
        Assert.AreEqual("wrong passphrase for the key", app.Text("MessageLine"));
        Assert.IsTrue(app.IsShown("PasswordField"), "a wrong passphrase keeps the field");

        app.SetValue("PasswordField", "fixture-passphrase");
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
    }

    [TestMethod]
    public async Task Password_keyboard_interactive_and_wrong_passwords()
    {
        await using AppDriver app = await StartAsync();

        foreach (string target in new[] { Modern, Keyboard })
        {
            _ = await app.ConnectAsync(target, password: "definitely-wrong", expectConnected: false);
            Assert.AreEqual("authentication failed: the server refused the password", app.Text("MessageLine"), target);
            Assert.IsTrue(AppDriver.PillText(app.Pills()[0]).EndsWith("failed", StringComparison.Ordinal), target);

            string status = await app.ConnectAsync(target, password: Password);
            StringAssert.StartsWith(status, "connected", target);
            Assert.AreEqual(string.Empty, app.Text("MessageLine"), "a success clears the message");
            app.Invoke("ConnectButton");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnect");
        }
    }

    [TestMethod]
    public async Task Changed_key_and_legacy_server_fail_inline_without_a_prompt()
    {
        await using AppDriver app = await StartAsync();
        byte[] other = new byte[51];
        Random.Shared.NextBytes(other);
        File.WriteAllText(app.KnownHostsPath, $"[127.0.0.1]:2222 ssh-ed25519 {Convert.ToBase64String(other)}\n");

        _ = await app.ConnectAsync(Modern, password: Password, expectConnected: false);
        StringAssert.StartsWith(app.Text("MessageLine"), "host key changed for [127.0.0.1]:2222 — server sent ED25519 SHA256:");
        StringAssert.Contains(app.Text("MessageLine"), ", stored SHA256:");
        Assert.AreEqual(0, app.HostKeyPrompts);

        _ = await app.ConnectAsync(Legacy, password: Password, expectConnected: false);
        string legacy = app.Text("MessageLine");
        StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "failed");
        Assert.AreEqual("no common key exchange: server offers only diffie-hellman-group14-sha1", legacy, legacy);
        Assert.AreEqual(0, app.HostKeyPrompts);
    }

    [TestMethod]
    public async Task A_new_key_type_for_a_known_host_is_announced_with_no_as_default()
    {
        await using AppDriver app = await StartAsync();
        // The fixture has no P-521 host key: it will present ed25519 for a host
        // known_hosts only knows by an ECDSA key.
        byte[] other = new byte[40];
        Random.Shared.NextBytes(other);
        File.WriteAllText(app.KnownHostsPath, $"[127.0.0.1]:2222 ecdsa-sha2-nistp521 {Convert.ToBase64String(other)}\n");

        app.SetValue("TargetField", Modern);
        app.SelectAuth("password");
        app.SetValue("PasswordField", Password);
        app.Invoke("ConnectButton");
        AutomationElement dialog = await app.WaitDialogAsync(Short);
        string text = AppDriver.DialogText(dialog);
        StringAssert.Contains(text, "known_hosts has ECDSA for [127.0.0.1]:2222, but the server sent a new ED25519 key SHA256:");
        StringAssert.Contains(text, "trust and remember?");
        Assert.IsFalse(text.Contains("first connection", StringComparison.Ordinal), "this is not a first connection");
        Assert.IsTrue(AppDriver.DialogButton(dialog, "No").Current.HasKeyboardFocus, "No must be the default button");

        AppDriver.Click(AppDriver.DialogButton(dialog, "No"));
        await AppDriver.WaitAsync(() => app.Text("MessageLine").Contains("was not trusted", StringComparison.Ordinal), Short, "the not-trusted message");
        Assert.AreEqual(1, File.ReadAllLines(app.KnownHostsPath).Length, "declining must not append");
    }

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

    private async Task<(AppDriver App, Cdp Page)> ConnectedAsync(IDictionary<string, string>? env = null)
    {
        AppDriver app = await StartAsync(env);
        _ = await app.ConnectAsync(Modern, password: Password);
        Cdp page = await app.ActivePageAsync();
        await page.RunAsync("PS1='$ '; echo ready-$((40+2))");
        await page.WaitForAsync("ready-42");
        return (app, page);
    }

    [TestMethod]
    public async Task Ansi_256_and_truecolor_render_exactly()
    {
        (AppDriver app, Cdp page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync(
                "clear; for i in 0 1 2 3 4 5 6 7; do printf \"\\e[4${i}m  \"; done; printf \"\\e[0m\\n\"; " +
                "for i in 0 1 2 3 4 5 6 7; do printf \"\\e[10${i}m  \"; done; printf \"\\e[0m\\n\"; echo pal-$((1+1))");
            await page.WaitForAsync("pal-2");
            await Task.Delay(300);
            TerminalPixels shot = await page.CaptureAsync();
            for (int i = 0; i < 16; i++)
            {
                Assert.AreEqual(Ansi16[i], shot.Cell(2 * (i % 8), i / 8), $"ANSI colour {i}");
            }

            await page.RunAsync("clear; for i in $(seq 0 255); do printf \"\\e[48;5;${i}m \"; done; printf \"\\e[0m\\n\"; echo cube-$((2+2))");
            await page.WaitForAsync("cube-4");
            await Task.Delay(300);
            shot = await page.CaptureAsync();
            for (int i = 0; i < 256; i++)
            {
                Assert.AreEqual(Xterm256(i), shot.Cell(i % shot.Columns, i / shot.Columns), $"256-colour index {i}");
            }

            await page.RunAsync(
                "clear; awk 'BEGIN{for(i=0;i<80;i++)printf \"\\033[48;2;%d;%d;%dm \",i*3,255-i*3,128;print \"\\033[0m\"}'; " +
                "printf '\\e[38;2;255;100;0mTRUE\\e[0m\\n'; echo grad-$((3+3))");
            await page.WaitForAsync("grad-6");
            await Task.Delay(300);
            shot = await page.CaptureAsync();
            for (int i = 0; i < 80; i++)
            {
                Assert.AreEqual($"#{i * 3:X2}{255 - (i * 3):X2}80", shot.Cell(i, 0), $"24-bit cell {i}");
            }

            JsonElement word = await page.EvalAsync<JsonElement>("window.sshCellColors('TRUE')");
            Assert.AreEqual(0xFF6400, word.GetProperty("fg").GetInt32(), "TRUE is pure orange");
        }
    }

    [TestMethod]
    public async Task Programs_keys_paste_and_wide_characters()
    {
        (AppDriver app, Cdp page) = await ConnectedAsync();
        await using (app)
        {
            await page.RunAsync("echo \"$TERM $COLORTERM\"");
            await page.WaitForAsync("xterm-256color truecolor");

            // vim: Esc must reach it, or ':wq' would be typed into the file.
            await page.RunAsync("rm -f /tmp/acc.txt; vim -u NONE /tmp/acc.txt");
            await page.WaitForAsync("\n~ ");
            await page.TypeAsync("ihello-vim");
            await page.EscapeAsync();
            await page.RunAsync(":wq");
            await page.RunAsync("cat /tmp/acc.txt; echo vim-$((2+3))");
            await page.WaitForAsync("vim-5");
            Assert.IsTrue(await page.ContainsAsync("\nhello-vim"), "vim saved what was typed: Esc reached it");

            // less on a large file, to the end and out again.
            await page.RunAsync("seq 1 $((100000*2)) > /tmp/big.txt; less /tmp/big.txt");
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

            await page.RunAsync("tmux -L acc new -s acc");
            await page.WaitForAsync("[acc]");
            await page.RunAsync("tmux -L acc kill-server");
            // The probe reads the active buffer: tmux's status line lives on the
            // alternate screen, so it disappears as soon as tmux has exited.
            var tmuxGone = Stopwatch.StartNew();
            while (await page.ContainsAsync("[acc]"))
            {
                Assert.IsTrue(tmuxGone.Elapsed < Short, "tmux did not exit");
                await Task.Delay(100);
            }

            Note($"tmux gone after {tmuxGone.ElapsedMilliseconds} ms");
            await page.RunAsync("echo tmux-$((7+1))");
            await page.WaitForAsync("tmux-8");

            // Ctrl+C interrupts.
            await page.RunAsync("sleep 30");
            await Task.Delay(300);
            var watch = Stopwatch.StartNew();
            await page.CtrlAsync('c');
            await page.RunAsync("echo intr-$((7+7))");
            await page.WaitForAsync("intr-14", TimeSpan.FromSeconds(5));
            Note($"Ctrl+C on sleep → prompt: {watch.ElapsedMilliseconds} ms");

            // Bracketed paste: nothing runs until Enter.
            _ = await page.EvalAsync<object>("window.sshPaste('echo p-$((8+8))\\necho q-$((9+9))')");
            await Task.Delay(700);
            Assert.IsFalse(await page.ContainsAsync("p-16"), "a pasted newline must not execute");
            await page.EnterAsync();
            await page.WaitForAsync("q-18");
            Assert.IsTrue(await page.ContainsAsync("p-16"));

            // Wide characters take two cells.
            await page.RunAsync("printf 'W%s:A\\U0001F642B\\u6F22C\\n' ''");
            await page.WaitForAsync("W:A");
            JsonElement cells = await page.EvalAsync<JsonElement>("window.sshCells('W:A', 9)");
            Assert.AreEqual(
                "W1 :1 A1 🙂2 0 B1 漢2 0 C1",
                string.Join(' ', cells.EnumerateArray().Select(c => $"{c[0].GetString()}{c[1].GetInt32()}")));

            // Resize: the remote sees the new grid.
            JsonElement before = await page.EvalAsync<JsonElement>("window.sshGeometry()");
            app.Resize(1000, 640);
            await Task.Delay(800);
            JsonElement after = await page.EvalAsync<JsonElement>("window.sshGeometry()");
            int cols = after.GetProperty("cols").GetInt32();
            int rows = after.GetProperty("rows").GetInt32();
            Assert.AreNotEqual(before.GetProperty("cols").GetInt32(), cols, "the grid follows the window");
            await page.RunAsync("echo size-$(stty size | tr ' ' x)");
            await page.WaitForAsync($"size-{rows}x{cols}");
            StringAssert.EndsWith(app.Text("StatusLine"), $" · {cols}×{rows}");

            // exit closes the tab cleanly and keeps the scrollback.
            await page.RunAsync("exit");
            await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("disconnected", StringComparison.Ordinal), Short, "disconnected");
            Assert.AreEqual("disconnected · connection closed", app.Text("StatusLine"));
            StringAssert.EndsWith(AppDriver.PillText(app.Pills()[0]), "closed");
            Assert.IsTrue(await page.ContainsAsync("intr-14"), "the scrollback stays readable");
        }
    }

    // ========================================================= tabs, window

    [TestMethod]
    public async Task Five_tabs_keys_closing_and_a_server_going_away()
    {
        await using AppDriver app = await StartAsync();
        var pages = new List<Cdp>();
        for (int i = 0; i < 5; i++)
        {
            if (i > 0)
            {
                app.Invoke("NewTabButton");
                await AppDriver.WaitAsync(() => app.Pills().Length == i + 1, Short, $"tab {i + 1}");
            }

            _ = i % 2 == 0
                ? await app.ConnectAsync(Modern, password: Password)
                : await app.ConnectAsync(Modern, keyPath: Out("client_ed25519"));
            Cdp page = await app.ActivePageAsync();
            Assert.IsFalse(pages.Contains(page), "each tab has its own terminal");
            pages.Add(page);
            await page.RunAsync($"PS1='$ '; echo tab-{i}-$(({i}*100+1)); top -d 1");
            await page.WaitForAsync("load average");
        }

        Assert.AreEqual(1, app.HostKeyPrompts);
        Note($"five connected tabs running top: {app.WorkingSetMb():0} MB working set, {app.WorkingSetMb(privateBytes: true):0} MB private (app + WebView2)");

        // Every tab kept its program and output while hidden.
        for (int i = 0; i < 5; i++)
        {
            AppDriver.Click(app.Pills()[i]);
            await WaitActiveAsync(app, pages[i]);
            Assert.IsTrue(await pages[i].ContainsAsync("load average"), $"tab {i} still runs top");
        }

        // A hidden tab keeps receiving output at full speed.
        await pages[4].TypeAsync("q");
        await pages[4].RunAsync("seq 1 300000; echo bg-$((12+12))");
        AppDriver.Click(app.Pills()[0]);
        var watch = Stopwatch.StartNew();
        await pages[4].WaitForAsync("bg-24", TimeSpan.FromSeconds(60));
        Note($"300 000 lines in a hidden tab: {watch.ElapsedMilliseconds} ms");

        // Ctrl+Tab cycles even while vim has the keyboard; Ctrl+Shift+Tab goes back.
        await pages[0].TypeAsync("q");
        await pages[0].RunAsync("vim -u NONE");
        await pages[0].WaitForAsync("\n~ ");
        await pages[0].KeyAsync("Tab", "Tab", 9, modifiers: 2);
        await WaitActiveAsync(app, pages[1]);
        await pages[1].KeyAsync("Tab", "Tab", 9, modifiers: 10);
        await WaitActiveAsync(app, pages[0]);
        Assert.IsTrue(await pages[0].ContainsAsync("\n~ "), "vim did not see the tab keys");

        // Ctrl+Shift+T opens and shows a new tab; Ctrl+Shift+W asks before
        // closing a connected one.
        await pages[0].CtrlAsync('t', shift: true);
        await AppDriver.WaitAsync(() => app.Pills().Length == 6 && app.Text("StatusLine") == "not connected", Short, "Ctrl+Shift+T");
        Assert.AreEqual("new tab", app.Pills()[5].Current.Name);
        AppDriver.Click(app.Pills()[1]);
        await WaitActiveAsync(app, pages[1]);
        await pages[1].CtrlAsync('w', shift: true);
        AutomationElement dialog = await app.WaitDialogAsync(Short);
        Assert.AreEqual("close this session?", AppDriver.DialogText(dialog).Trim());
        AppDriver.Click(AppDriver.DialogButton(dialog, "No"));
        await Task.Delay(300);
        Assert.AreEqual(6, app.Pills().Length, "No keeps the tab");
        await pages[1].CtrlAsync('w', shift: true);
        AppDriver.Click(AppDriver.DialogButton(await app.WaitDialogAsync(Short), "Yes"));
        await AppDriver.WaitAsync(() => app.Pills().Length == 5, Short, "the tab to close");
        pages.RemoveAt(1);

        // The server goes away: every tab says so and keeps its scrollback.
        Note(Fixture("down.sh").Trim());
        try
        {
            await AppDriver.WaitAsync(
                () => app.Pills().Take(4).All(p => AppDriver.PillText(p).EndsWith("closed", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30),
                "every connected tab to show closed");
            AppDriver.Click(app.Pills()[0]);
            StringAssert.StartsWith(app.Text("StatusLine"), "disconnected · ");
            // Tab 1 was in vim (alternate screen) when the server went away: the
            // tab must return to the normal screen, where the scrollback is.
            // (top cleared the screen that held its echo; top's last frame is
            // what the normal screen shows.)
            await pages[0].WaitForAsync("load average", TimeSpan.FromSeconds(5));
            Assert.IsFalse(await pages[0].ContainsAsync("\n~ "), "vim's alternate screen is gone");
        }
        finally
        {
            StringAssert.Contains(Fixture("up.sh"), "fixture is up");
        }

        // Reconnecting one tab leaves the others closed. The password is asked
        // again: it is never kept.
        Assert.AreEqual(string.Empty, ((ValuePattern)app.Get("PasswordField").GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
        app.SetValue("PasswordField", Password);
        StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
        Assert.IsTrue(app.Pills().Skip(1).Take(3).All(p => AppDriver.PillText(p).EndsWith("closed", StringComparison.Ordinal)));

        // Closing the window asks once with the count; No keeps it.
        app.Close();
        dialog = await app.WaitDialogAsync(Short);
        Assert.AreEqual("1 session open · close it?", AppDriver.DialogText(dialog).Trim());
        AppDriver.Click(AppDriver.DialogButton(dialog, "No"));
        await Task.Delay(500);
        Assert.IsFalse(app.HasExited);
        app.Close();
        AppDriver.Click(AppDriver.DialogButton(await app.WaitDialogAsync(Short), "Yes"));
        await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
    }

    private static async Task WaitActiveAsync(AppDriver app, Cdp page)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Short)
        {
            if (ReferenceEquals(await app.ActivePageAsync(), page))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("the expected tab did not become active");
    }

    [TestMethod]
    public async Task Minimum_window_fits_the_connect_row_and_status_line()
    {
        (AppDriver app, Cdp _) = await ConnectedAsync();
        await using (app)
        {
            // UI Automation works in physical pixels; the window minimum is in DIPs.
            double scale = GetDpiForWindow(new IntPtr(app.Window.Current.NativeWindowHandle)) / 96.0;
            app.Resize(1, 1);
            await Task.Delay(500);
            Rect window = app.Window.Current.BoundingRectangle;
            Note($"smallest window: {window.Width / scale:0}×{window.Height / scale:0} DIP at {scale * 100:0}%");
            Assert.AreEqual(900, window.Width / scale, 2, "minimum width");
            Assert.AreEqual(520, window.Height / scale, 2, "minimum height");
            foreach (string id in new[] { "TargetField", "AuthCombo", "ConnectButton", "StatusLine" })
            {
                AutomationElement element = app.Get(id);
                Rect bounds = element.Current.BoundingRectangle;
                Assert.IsTrue(bounds.Width > 0 && window.Contains(bounds), $"{id} {bounds} is outside the window {window}");
            }

            string status = app.Text("StatusLine");
            Note($"status at 900 px: {status}");
            Assert.IsTrue(status.Length > 80, "the long status line is still the full text (ellipsized on screen)");
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [TestMethod]
    public async Task Cursor_blink_follows_the_windows_animation_setting()
    {
        // Reads the user's setting and never changes it: it is global desktop
        // state, and a killed test run must not leave it altered. Whichever
        // way it is set, the cursor must follow it; the other state is a
        // manual check in ACCEPTANCE.md.
        bool animations = SystemParameters.ClientAreaAnimation;
        Note($"Windows animation effects are {(animations ? "on" : "off")}");
        (AppDriver app, Cdp page) = await ConnectedAsync();
        await using (app)
        {
            JsonElement probe = await page.EvalAsync<JsonElement>("window.sshProbe()");
            Assert.AreEqual(animations, probe.GetProperty("cursorBlink").GetBoolean());
        }
    }

    [TestMethod]
    public async Task A_flood_stays_bounded_and_ctrl_c_is_prompt()
    {
        (AppDriver app, Cdp page) = await ConnectedAsync();
        await using (app)
        {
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
                await Task.Delay(500);
            }

            Assert.IsTrue(await page.ContainsAsync("big-22"), "50 MB did not finish in 3 minutes");
            Note($"50 MB: {watch.Elapsed.TotalSeconds:0.0} s, working set {baseline:0} → peak {peak:0} MB, slowest UIA read {slowestUi} ms");
            Assert.IsTrue(slowestUi < 1000, $"UI stalled for {slowestUi} ms");

            // Nothing dropped: numbered lines streamed at full speed must reach
            // the terminal complete and in order (the last 9 000 still fit in
            // the 10 000-line scrollback).
            await page.RunAsync("seq 1 250000; echo seq-$((13+13))");
            await page.WaitForAsync("\nseq-26", TimeSpan.FromSeconds(60));
            int gaps = await page.EvalAsync<int>(
                "(() => { const l = window.sshProbe().buffer.split('\\n'); const e = l.lastIndexOf('seq-26'); let bad = 0;" +
                " for (let k = 1; k <= 9000; k++) { if (l[e - k] !== String(250001 - k)) bad++; } return e < 0 ? -1 : bad; })()");
            Assert.AreEqual(0, gaps, "lines 241001–250000 arrived complete and in order");

            // An endless flood: memory must level off, and Ctrl+C must land fast.
            await page.RunAsync("yes flood-line-with-some-width-to-it");
            await Task.Delay(3000);
            double early = app.WorkingSetMb();
            await Task.Delay(7000);
            double late = app.WorkingSetMb();
            watch.Restart();
            await page.CtrlAsync('c');
            await page.RunAsync("echo stop-$((10+10))");
            await page.WaitForAsync("stop-20", TimeSpan.FromSeconds(30));
            Note($"yes: working set {early:0} MB at 3 s, {late:0} MB at 10 s; Ctrl+C → prompt in {watch.ElapsedMilliseconds} ms");
            Assert.IsTrue(late - early < 150, $"memory grew {late - early:0} MB in 7 s of `yes`");
            Assert.IsTrue(watch.ElapsedMilliseconds < 5000, $"Ctrl+C took {watch.ElapsedMilliseconds} ms to show");
        }
    }
}
