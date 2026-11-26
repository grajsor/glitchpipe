using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// The README's screenshots, taken from the real exe against the WSL fixture
/// with made-up saved sessions (no real hosts). Only with SSH_SCREENSHOTS=1;
/// writes documentation/images/*.png.
/// </summary>
[TestClass]
[TestCategory("Screenshots")]
public sealed class Screenshots
{
    [TestMethod]
    public async Task Readme_screenshots()
    {
        if (Environment.GetEnvironmentVariable("SSH_SCREENSHOTS") != "1")
        {
            Assert.Inconclusive("set SSH_SCREENSHOTS=1 to retake the README screenshots");
        }

        string repo = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repo, "tests", "sshd", "up.sh")))
        {
            repo = Path.GetDirectoryName(repo)!;
        }

        string images = Path.Combine(repo, "documentation", "images");
        Directory.CreateDirectory(images);
        string exe = Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_EXE") is { Length: > 0 } published
            ? published
            : Path.Combine(repo, "Ssh.App.exe");
        string password = File.ReadAllText(Path.Combine(repo, "tests", "sshd", "out", "password")).Trim();
        string directory = Path.Combine(Path.GetTempPath(), "ssh-shots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        object Row(string name, string folder, string host, int port, string user, string auth, string keyPath = "", string terminal = "xterm-256color") =>
            new { name, folder, host, port, user, auth, keyPath, terminal };
        File.WriteAllText(Path.Combine(directory, "sessions.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            sessions = new[]
            {
                Row("pi5", "home", "pi5.lan", 22, "pi", "key"),
                Row("nas", "home", "nas.lan", 22, "admin", "password"),
                Row("build", "work", "build01.example.com", 22, "ci", "key", "~/.ssh/id_ed25519", "xterm-direct"),
                Row("router", "work", "10.0.0.1", 2222, "admin", "password", terminal: "xterm"),
                Row("test server", "lab", "127.0.0.1", 2222, "sshtest", "password"),
            },
        }));

        await using AppDriver app = await AppDriver.StartAsync(exe, directory);
        try
        {
            app.Resize(1440, 860);
            await app.ShowDrawerAsync();
            Console.WriteLine($"drawer element hwnd {app.Get("SessionDrawer").Current.NativeWindowHandle} rect {app.Get("SessionDrawer").Current.BoundingRectangle}");
            var mine = new PropertyCondition(AutomationElement.ProcessIdProperty, app.Window.Current.ProcessId);
            foreach (AutomationElement top in AutomationElement.RootElement.FindAll(TreeScope.Children, mine))
            {
                Console.WriteLine($"top '{top.Current.ClassName}' '{top.Current.Name}' hwnd {top.Current.NativeWindowHandle} rect {top.Current.BoundingRectangle}");
            }
            await app.HideDrawerAsync();

            // The connect screen is the form alone, at full width, the drawer closed.
            await app.HideDrawerAsync();
            await app.EditSavedAsync("nas");
            await AppDriver.WaitAsync(() => app.Value("UserField") == "admin", TimeSpan.FromSeconds(10), "the form");
            ((TogglePattern)app.Get("StartupCheck").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            app.Invoke("SaveSessionButton");
            await AppDriver.WaitAsync(() => app.Text("MessageLine").StartsWith("saved", StringComparison.Ordinal), TimeSpan.FromSeconds(10), "saved");
            await Task.Delay(500);
            Shot(app, Path.Combine(images, "connect-screen.png"));

            // The drawer over a connected tab: the drawer is a popup window of
            // its own, so it is captured and drawn over the main window's shot.
            await app.EditSavedAsync("test server");
            await AppDriver.WaitAsync(() => app.Value("PortField") == "2222", TimeSpan.FromSeconds(10), "the test server in the form");
            app.SetValue("PasswordField", password);
            StringAssert.StartsWith(await app.PressConnectAsync(), "connected");
            await app.ShowDrawerAsync();
            await Task.Delay(600);
            Shot(app, Path.Combine(images, "drawer.png"), withPopup: true);

            // The connected terminal, drawer closed and the shell itself typed into.
            await app.HideDrawerAsync();
            Term page = await app.ActiveTerminalAsync();
            await page.RunAsync("htop");
            await Task.Delay(2500);
            Shot(app, Path.Combine(images, "connected.png"));
            await page.TypeAsync("q");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// The main window's pixels, and with <paramref name="withPopup"/> the
    /// drawer popup drawn over them where it sits on screen (a popup is a
    /// separate window, which a capture of the window alone cannot show).
    /// </summary>
    private static void Shot(AppDriver app, string path, bool withPopup = false)
    {
        IntPtr window = new(app.Window.Current.NativeWindowHandle);
        TerminalPixels background = TerminalPixels.Capture(window, 0, 0, 1, 1);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, background.Width, background.Height));
            drawing.DrawImage(background.Image, new Rect(0, 0, background.Width, background.Height));
            if (withPopup && PopupWindow(app) is { } popup && popup != IntPtr.Zero)
            {
                TerminalPixels front = TerminalPixels.Capture(popup, 0, 0, 1, 1);
                Point origin = Offset(window, popup);
                drawing.DrawImage(front.Image, new Rect(origin.X, origin.Y, front.Width, front.Height));
            }
        }

        var bitmap = new RenderTargetBitmap(background.Width, background.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>
    /// The drawer's popup window: a WPF popup is a top-level window of its own
    /// with WPF's own window class, so it is found as the app's visible
    /// top-level window that is not the main one.
    /// </summary>
    private static IntPtr PopupWindow(AppDriver app)
    {
        var main = new IntPtr(app.Window.Current.NativeWindowHandle);
        var process = (uint)app.Window.Current.ProcessId;
        IntPtr found = IntPtr.Zero;
        _ = EnumWindows(
            (window, state) =>
            {
                _ = GetWindowThreadProcessId(window, out uint owner);
                if (owner == process && window != main && IsWindowVisible(window))
                {
                    found = window;
                    return false;
                }

                return true;
            },
            IntPtr.Zero);
        return found;
    }

    private static Point Offset(IntPtr background, IntPtr popup)
    {
        var origin = new NativePoint();
        _ = ClientToScreen(background, ref origin);
        var front = new NativePoint();
        _ = ClientToScreen(popup, ref front);
        return new Point(front.X - origin.X, front.Y - origin.Y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    private delegate bool EnumWindowProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
}
