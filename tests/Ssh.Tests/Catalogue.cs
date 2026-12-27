using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// The screen catalogue (UI redo design 8): every screen and state of the real
/// exe, with made-up sessions, rendered to PNGs in SSH_CATALOGUE_OUT. Each
/// window is captured by its handle, so popups (menus, the drawer, cards) are
/// in the picture and nothing depends on what is on screen. Only with
/// SSH_ACCEPTANCE=1 and SSH_CATALOGUE_OUT set.
/// </summary>
[TestClass]
[TestCategory("Catalogue")]
public sealed class Catalogue
{
    private static string Out => Environment.GetEnvironmentVariable("SSH_CATALOGUE_OUT") ?? string.Empty;

    /// <summary>The sessions every catalogue and layout run starts with.</summary>
    internal static string SessionsJson() => JsonSerializer.Serialize(new
    {
        version = 4,
        folders = new List<string> { "CI", "home", "work" },
        sessions = new object[]
        {
            new { name = "WinCI-PF", folder = "CI", host = "192.0.2.12", port = 22, user = "test", auth = "password", forwards = "L 4096:127.0.0.1:4096\nR 0.0.0.0:9000:127.0.0.1:22" },
            new { name = "home.host.test ++ home-PC (office)", folder = "home", host = "home.host.test", port = 22, user = "bmr", auth = "key" },
            new { name = "198.51.100.22 ++ nas-storage", folder = "home", host = "198.51.100.22", port = 22, user = "admin", auth = "password" },
            new { name = "pi5.local", folder = "home", host = "pi5.local", port = 22, user = "pi", auth = "key" },
            new { name = "ARM-Oracle ARKO", folder = "work", host = "10.0.0.1", port = 2222, user = "opc", auth = "key", keyPath = "~/.ssh/id_ed25519", colour = "red" },
            new { name = "winvm", folder = "work", host = "192.0.2.10", port = 3389, user = "test", auth = "password", protocol = "rdp" },
            new { name = "ask-user", folder = "work", host = "192.0.2.3", port = 22, user = "", askUser = true, auth = "password", proxy = "socks5://192.0.2.3:1080" },
        },
    });

    [TestMethod]
    public async Task Screens()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE") != "1" || Out.Length == 0)
        {
            Assert.Inconclusive("set SSH_ACCEPTANCE=1 and SSH_CATALOGUE_OUT to render the screen catalogue");
        }

        Directory.CreateDirectory(Out);
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
            ? published
            : throw new InvalidOperationException("SSH_ACCEPTANCE_EXE is not set");
        string directory = Path.Combine(Path.GetTempPath(), "ssh-catalogue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "sessions.json"), SessionsJson());
        try
        {
            // Settings' agent keys card shows a test agent's two keys, never the VM's agent.
            string keys = Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out");
            using var agent = new TestAgent(
                new Renci.SshNet.PrivateKeyFile(Path.Combine(keys, "client_ed25519")),
                new Renci.SshNet.PrivateKeyFile(Path.Combine(keys, "client_rsa3072")));
            await using AppDriver app = await AppDriver.StartAsync(
                exe,
                directory,
                new Dictionary<string, string> { ["SSH_AUTH_SOCK"] = agent.PipePath },
                args: ["sshtest@127.0.0.1:1"]);
            app.Resize(1100, 900);
            await AppDriver.WaitAsync(
                () => app.Pills().Length == 1 && app.IsShown("StatusReconnect"),
                TimeSpan.FromSeconds(10),
                "the failed tab");
            Shot(app, "14-ended-tab");

            app.Invoke("TabMenuButton");
            await Task.Delay(500);
            Shot(app, "08-tab-menu");
            await app.EscapeAsync();
            await Task.Delay(300);

            await app.OpenContextMenuAsync(app.Pills()[0]);
            await Task.Delay(500);
            Shot(app, "09-pill-menu");
            await app.EscapeAsync();
            await Task.Delay(300);

            await app.OpenNewConnectionAsync();
            await Task.Delay(300);
            Shot(app, "01-new-form");

            // New key…, a page of the dialog (PLAN.md 2.3); Escape goes back without making one.
            app.SelectAuth("key"); // no default key here: the form opened on password
            app.SelectCombo("KeyPathField", "New Key…");
            await AppDriver.WaitAsync(() => app.Find("NewKeyName") is not null, TimeSpan.FromSeconds(5), "the new key box");
            await Task.Delay(300);
            Shot(app, "19-new-key");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("NewKeyName") is null, TimeSpan.FromSeconds(5), "the form back");

            app.Invoke("AdvancedButton");
            await AppDriver.WaitAsync(() => app.Find("JumpCombo") is not null, TimeSpan.FromSeconds(5), "the advanced options");
            await TwoShotsAsync(app, "02-new-advanced");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, TimeSpan.FromSeconds(5), "the dialog closed");

            await app.EditSavedAsync("WinCI-PF");
            await ShowAdvancedAsync(app);
            await TwoShotsAsync(app, "03-ssh-edit");
            await ScrollFormAsync(app, 100);
            Shot(app, "15-form-forwards");
            app.Invoke("EditForwardsButton");
            await AppDriver.WaitAsync(() => app.Find("ForwardRows") is not null, TimeSpan.FromSeconds(5), "the forwards editor");
            await Task.Delay(300);
            Shot(app, "16-forwards-editor");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("ForwardRows") is null, TimeSpan.FromSeconds(5), "the form back");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, TimeSpan.FromSeconds(5), "the dialog closed");

            await app.EditSavedAsync("winvm");
            await ShowAdvancedAsync(app);
            await TwoShotsAsync(app, "05-rdp-edit");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, TimeSpan.FromSeconds(5), "the dialog closed");

            await app.OpenSettingsAsync();
            foreach ((string page, string shot) in new[]
            {
                ("SettingsPageAppearance", "06-settings-appearance"),
                ("SettingsPageTerminal", "06-settings-terminal"),
                ("SettingsPageConnections", "06-settings-connections"),
                ("SettingsPageFiles", "06-settings-files"),
                ("SettingsPageStartup", "06-settings-startup"),
                ("SettingsPageCommands", "06-settings-commands"),
            })
            {
                app.Invoke(page);
                await Task.Delay(300);
                Shot(app, shot);
                if (page == "SettingsPageTerminal")
                {
                    // The highlight card at the page's foot, its preview included: the switch on,
                    // then the page scrolled to its end.
                    ((TogglePattern)app.Get("HighlightCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
                    ((ScrollPattern)app.Get("FormScroll").GetCurrentPattern(ScrollPattern.Pattern)).SetScrollPercent(ScrollPattern.NoScroll, 100);
                    await Task.Delay(300);
                    Shot(app, "06-settings-highlight");
                }

                if (page == "SettingsPageConnections")
                {
                    // The agent keys card, at the page's foot: focus scrolls it into view.
                    await AppDriver.WaitAsync(() => app.Text("AgentKeysMessage").Contains("2 keys", StringComparison.Ordinal), TimeSpan.FromSeconds(5), "the agent's keys");
                    app.Get("AgentKeyField").SetFocus();
                    await Task.Delay(300);
                    Shot(app, "06-settings-agent-keys");
                }
            }

            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => !app.IsShown("SettingsCard"), TimeSpan.FromSeconds(5), "the settings card closed");

            await app.ShowDrawerAsync();
            await Task.Delay(400);
            Shot(app, "07-drawer");
            await app.HideDrawerAsync();

            await app.OpenImportAsync();
            await Task.Delay(400);
            Shot(app, "10-import");
            app.Invoke("ImportCancelButton");
            await AppDriver.WaitAsync(() => !app.IsShown("ImportSheet"), TimeSpan.FromSeconds(5), "the import sheet closed");

            await app.OpenExportAsync();
            await Task.Delay(400);
            Shot(app, "11-export");
            app.Invoke("ExportCancelButton");
            await AppDriver.WaitAsync(() => !app.IsShown("ExportSheet"), TimeSpan.FromSeconds(5), "the export sheet closed");

            await app.EditSavedAsync("WinCI-PF");
            await ShowAdvancedAsync(app);
            app.ResizeWhileModal(900, 520);
            await Task.Delay(400);
            await TwoShotsAsync(app, "12-smallest-window");
            await app.EscapeAsync();
            await AppDriver.WaitAsync(() => app.Find("ConnectDialog") is null, TimeSpan.FromSeconds(5), "the dialog closed");
            await app.ClosePillAsync(0);
            await AppDriver.WaitAsync(
                () => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"),
                TimeSpan.FromSeconds(5),
                "the empty state");
            await Task.Delay(300);
            Shot(app, "13-empty-state");

            // The terminal's own question: a saved session with no user asks
            // Username: before it opens the connection (no server needed).
            await app.OpenSavedAsync("ask-user");
            Term term = await app.ActiveTerminalAsync();
            await term.WaitForAsync("Username:", TimeSpan.FromSeconds(10));
            await Task.Delay(300);
            Shot(app, "17-terminal-question");
            await app.ClosePillAsync(0);
            if (app.IsShown("ConfirmCancelButton"))
            {
                _ = await app.WaitConfirmAsync();
                app.ConfirmYes();
            }

            await AppDriver.WaitAsync(
                () => app.PillCount() == 0 && app.IsShown("EmptyNewConnection"),
                TimeSpan.FromSeconds(10),
                "the question tab closed");

            // RDP has no terminal, so its login is the tab's centred dialog.
            await app.OpenSavedAsync("winvm");
            await AppDriver.WaitAsync(() => app.IsShown("RdpLoginDialog"), TimeSpan.FromSeconds(10), "the RDP login dialog");
            await Task.Delay(300);
            Shot(app, "18-rdp-login");
            app.Invoke("RdpLoginCancel");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").Contains("login cancelled", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10),
                "the cancelled RDP login");
            await app.ClosePillAsync(0);
            if (app.IsShown("ConfirmCancelButton"))
            {
                _ = await app.WaitConfirmAsync();
                app.ConfirmYes();
            }

            // The update pill and card (PLAN.md Updates): a second app, offered
            // a signed release by the acceptance test's loopback releases API.
            string updateDirectory = Path.Combine(directory, "update");
            Directory.CreateDirectory(updateDirectory);
            File.WriteAllText(Path.Combine(updateDirectory, "sessions.json"), SessionsJson());
            byte[] offered = File.ReadAllBytes(exe);
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            string signature = Convert.ToBase64String(key.SignData(
                offered,
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence));
            (System.Net.HttpListener server, Task serving, string url) = AcceptanceTests.StartUpdateServer(offered, signature, "261299.1");
            try
            {
                await using AppDriver updating = await AppDriver.StartAsync(
                    exe,
                    updateDirectory,
                    new Dictionary<string, string>
                    {
                        ["SSH_UPDATE_URL"] = url,
                        ["SSH_UPDATE_KEY"] = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                        ["SSH_UPDATE_VERSION"] = "261213.2",
                        ["SSH_UPDATE_DELAY_MS"] = "500",
                    },
                    // A failed tab, as the first app: a start with no tab opens the
                    // new connection form, which disables the title bar and the pill.
                    args: ["sshtest@127.0.0.1:1"]);
                updating.Resize(1100, 900);
                await AppDriver.WaitAsync(
                    () => updating.Pills().Length == 1 && updating.IsShown("StatusReconnect"),
                    TimeSpan.FromSeconds(10),
                    "the failed tab");
                await AppDriver.WaitAsync(() => updating.IsShown("UpdatePill"), TimeSpan.FromSeconds(30), "the update pill");
                await Task.Delay(300);
                Shot(updating, "20-update-pill");
                AppDriver.Click(updating.Get("UpdatePill"));
                await AppDriver.WaitAsync(() => updating.IsShown("UpdateCard"), TimeSpan.FromSeconds(5), "the update card");
                await Task.Delay(300);
                Shot(updating, "20-update-card");

                // About's version row offers the same update (PLAN.md Updates).
                await updating.EscapeAsync();
                await AppDriver.WaitAsync(() => !updating.IsShown("UpdateCard"), TimeSpan.FromSeconds(5), "the card closed");
                updating.Invoke("TabMenuButton");
                AppDriver.Click(await updating.WaitMenuItemAsync("About", TimeSpan.FromSeconds(5)));
                await AppDriver.WaitAsync(
                    () => updating.Find("AboutDialog") is not null && updating.Text("AboutVersionNote") == "click to update",
                    TimeSpan.FromSeconds(30),
                    "About offers the update");
                await Task.Delay(300);
                Shot(updating, "20-update-about");
            }
            finally
            {
                server.Stop();
                server.Close();
                try
                {
                    await serving;
                }
                catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or IOException)
                {
                    // The loop ends when the listener stops.
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // The app may still hold a file for a moment; the folder is in %TEMP%.
            }
        }
    }

    /// <summary>
    /// The main window and every other visible window of the app (menus, the
    /// drawer and cards are popup windows), each captured with PrintWindow and
    /// laid out where it sits on screen, as one bitmap whose 0,0 is the main
    /// window's top-left, in physical pixels. With <paramref name="all"/> the
    /// bitmap holds every window whole, on a transparent ground, with 0,0 at
    /// their common top-left: for a picture of two of the app's windows.
    /// </summary>
    internal static BitmapSource CaptureWindow(AppDriver app, bool all = false)
    {
        var main = new IntPtr(app.Window.Current.NativeWindowHandle);
        uint process = (uint)app.Window.Current.ProcessId;
        var windows = new List<IntPtr> { main };
        _ = EnumWindows(
            (window, state) =>
            {
                _ = GetWindowThreadProcessId(window, out uint owner);
                if (owner == process && window != main && IsWindowVisible(window))
                {
                    windows.Add(window);
                }

                return true;
            },
            IntPtr.Zero);

        _ = GetWindowRect(main, out NativeRect origin);
        if (all)
        {
            foreach (IntPtr window in windows)
            {
                _ = GetWindowRect(window, out NativeRect at);
                origin.Left = Math.Min(origin.Left, at.Left);
                origin.Top = Math.Min(origin.Top, at.Top);
                origin.Right = Math.Max(origin.Right, at.Right);
                origin.Bottom = Math.Max(origin.Bottom, at.Bottom);
            }
        }

        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(all ? Brushes.Transparent : Brushes.Black, null, new Rect(0, 0, origin.Right - origin.Left, origin.Bottom - origin.Top));
            foreach (IntPtr window in windows)
            {
                if (Print(window) is not { } image)
                {
                    continue;
                }

                _ = GetWindowRect(window, out NativeRect at);
                drawing.DrawImage(image, new Rect(at.Left - origin.Left, at.Top - origin.Top, image.PixelWidth, image.PixelHeight));
            }
        }

        var bitmap = new RenderTargetBitmap(origin.Right - origin.Left, origin.Bottom - origin.Top, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>The capture above, saved as a PNG at <paramref name="path"/>.</summary>
    internal static void CatalogueShot(AppDriver app, string path, bool all = false)
    {
        BitmapSource bitmap = CaptureWindow(app, all);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(path);
        encoder.Save(file);
    }

    private static void Shot(AppDriver app, string name) => CatalogueShot(app, Path.Combine(Out, name + ".png"));

    private static async Task ShowAdvancedAsync(AppDriver app)
    {
        // Editing from the drawer can leave it open over the form.
        await app.HideDrawerAsync();
        if (app.Find("JumpCombo") is null)
        {
            app.Invoke("AdvancedButton");
            await AppDriver.WaitAsync(() => app.Find("JumpCombo") is not null, TimeSpan.FromSeconds(5), "the advanced options");
        }
    }

    /// <summary>The form scrolled to its top (<c>-a</c>) and to its bottom (<c>-b</c>).</summary>
    private static async Task TwoShotsAsync(AppDriver app, string name)
    {
        await ScrollFormAsync(app, 0);
        Shot(app, name + "-a");
        await ScrollFormAsync(app, 100);
        Shot(app, name + "-b");
        await ScrollFormAsync(app, 0);
    }

    /// <summary>Scrolls the connect form's own scroll area: the nearest scrollable ancestor of <c>FormName</c>.</summary>
    private static async Task ScrollFormAsync(AppDriver app, double percent)
    {
        AutomationElement? current = app.Find("FormName");
        while (current is not null)
        {
            if (current.GetCurrentPropertyValue(AutomationElement.IsScrollPatternAvailableProperty) is true)
            {
                var scroll = (ScrollPattern)current.GetCurrentPattern(ScrollPattern.Pattern);
                // A text box has a scroll pattern of its own: the form's is the
                // first ancestor that scrolls vertically.
                if (scroll.Current.VerticallyScrollable)
                {
                    scroll.SetScrollPercent(ScrollPattern.NoScroll, percent);
                    break;
                }
            }

            current = TreeWalker.RawViewWalker.GetParent(current);
        }

        await Task.Delay(300);
    }

    private static BitmapSource? Print(IntPtr window)
    {
        _ = GetWindowRect(window, out NativeRect rect);
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr memory = CreateCompatibleDC(screen);
        IntPtr bitmap = CreateCompatibleBitmap(screen, width, height);
        IntPtr old = SelectObject(memory, bitmap);
        try
        {
            if (!PrintWindow(window, memory, 2))
            {
                throw new InvalidOperationException($"the window 0x{window:X} gave no picture");
            }

            _ = SelectObject(memory, old);
            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            _ = SelectObject(memory, old);
            _ = DeleteObject(bitmap);
            _ = DeleteDC(memory);
            _ = ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr dc);

    [TestMethod]
    public async Task Viewer()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE") != "1" || Out.Length == 0)
        {
            Assert.Inconclusive("set SSH_ACCEPTANCE=1 and SSH_CATALOGUE_OUT to render the screen catalogue");
        }

        Directory.CreateDirectory(Out);
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
            ? published
            : throw new InvalidOperationException("SSH_ACCEPTANCE_EXE is not set");
        string directory = Path.Combine(Path.GetTempPath(), "ssh-catalogue-viewer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string[] hostKey = FixtureHost.ReadLog("host_ed25519.pub").Trim().Split(' ');
            File.WriteAllText(
                Path.Combine(directory, "known_hosts"),
                $"[{FixtureHost.Address}]:2222 {hostKey[0]} {hostKey[1]}\n");
            File.WriteAllText(Path.Combine(directory, "sessions.json"), JsonSerializer.Serialize(new
            {
                version = 5,
                folders = Array.Empty<string>(),
                sessions = new object[]
                {
                    new { name = "fixture", folder = string.Empty, host = FixtureHost.Address, port = 2222, user = "sshtest", auth = "password", keyPath = string.Empty, terminal = "xterm-256color" },
                },
            }));
            AppDriver.SavePasswordFor(directory, $"sshtest@{FixtureHost.Address}:2222", FixtureHost.ReadLog("password").Trim());
            string local = Path.Combine(directory, "art");
            Directory.CreateDirectory(local);
            File.WriteAllBytes(Path.Combine(local, "scene.nfo"), ArtBytes());

            string crashDirectory = Path.Combine(directory, "crash");
            Directory.CreateDirectory(crashDirectory);
            await using AppDriver app = await AppDriver.StartAsync(
                exe,
                directory,
                new Dictionary<string, string> { ["SSH_CRASH_DIR"] = crashDirectory },
                args: ["sshtest@127.0.0.1:1"]);
            app.Resize(1100, 900);
            await AppDriver.WaitAsync(() => app.Find("DrawerButton") is not null, TimeSpan.FromSeconds(15), "the window is ready");
            await app.OpenSavedAsync("fixture");
            await AppDriver.WaitAsync(
                () => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20),
                "the fixture tab connects");
            app.Invoke("TabMenuButton");
            await Task.Delay(400);
            AppDriver.Click(await app.WaitMenuItemAsync("Files (SFTP)", TimeSpan.FromSeconds(10)));
            await AppDriver.WaitAsync(
                () => app.PillTitle(app.Pills().Length - 1).StartsWith("files ·", StringComparison.Ordinal), // the first tab may still be there
                TimeSpan.FromSeconds(10),
                "the file tab");
            app.SetValue("LocalPath", local);
            app.Get("LocalPath").SetFocus();
            await app.KeyAsync(0x0D);
            await AppDriver.WaitAsync(() => app.Value("LocalPath") == local, TimeSpan.FromSeconds(10), "the art folder");
            AutomationElement? row = null;
            await AppDriver.WaitAsync(
                () =>
                {
                    row = app.Get("LocalFiles").FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "scene.nfo"));
                    return row is not null;
                },
                TimeSpan.FromSeconds(10),
                "the scene file");
            ((System.Windows.Automation.SelectionItemPattern)row!.GetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern)).Select();
            row.SetFocus();
            await app.KeyAsync(0x72);
            await AppDriver.WaitAsync(() => app.IsShown("ViewerText"), TimeSpan.FromSeconds(10), "the viewer");
            await Task.Delay(600);
            Shot(app, "18-viewer");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static byte[] ArtBytes()
    {
        var bytes = new List<byte>();
        void Line(params byte[] content)
        {
            bytes.AddRange(content);
            bytes.Add(0x0D);
            bytes.Add(0x0A);
        }

        for (int row = 0; row < 6; row++)
        {
            Line([.. Enumerable.Repeat((byte)0xDB, 12)]);
        }

        Line([.. Enumerable.Repeat((byte)0xDC, 12)]);
        Line([.. Enumerable.Repeat((byte)0xDF, 12)]);
        Line([.. Enumerable.Range(0, 4).SelectMany(_ => new byte[] { 0xB0, 0xB1, 0xB2 })]);
        Line([0xC9, .. Enumerable.Repeat((byte)0xCD, 10), 0xBB]);
        Line([0xBA, .. "  scene   "u8.ToArray(), 0xBA]);
        Line([0xC8, .. Enumerable.Repeat((byte)0xCD, 10), 0xBC]);
        Line([0xDA, .. Enumerable.Repeat((byte)0xC4, 10), 0xBF]);
        Line([0xB3, .. Enumerable.Repeat((byte)0x20, 10), 0xB3]);
        Line([0xC0, .. Enumerable.Repeat((byte)0xC4, 10), 0xD9]);
        return [.. bytes];
    }
}
