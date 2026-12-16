using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The question card's window among other apps' windows, and the notice it shows once.</summary>
public sealed partial class AcceptanceTests
{
    /// <summary>
    /// The user, 2026-12-03: the clipboard notice lay over Chrome. A remote
    /// desktop that connects while another app is in front shows its notice
    /// behind that app, above shh's own window.
    /// </summary>
    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_question_stays_behind_another_app_in_front()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), $$"""
            { "version": 3, "sessions": [
              { "name": "xrdp", "folder": "", "host": "{{FixtureHost.Address}}", "port": 3390, "user": "sshtest",
                "auth": "password", "protocol": "rdp", "rdp": {} } ] }
            """);
        AppDriver.SavePasswordFor(_directory, $"rdp:sshtest@{FixtureHost.Address}:3390", Password);
        // shh's window at the left, clear of the other app at the screen's right
        // edge: its default size reaches that spot on a big screen (gate 684).
        WindowPlacement.Save(new WindowPlacement(40, 40, 1000, 640, false), Path.Combine(_directory, "window.json"));
        await using AppDriver app = await StartAsync(clipboardNoticed: false);
        IntPtr main = new(app.Window.Current.NativeWindowHandle);
        using var other = new OtherApp();
        AutomationElement otherWindow = AutomationElement.FromHandle(other.Handle);
        await OpenSavedSessionAsync(app, "xrdp");
        try
        {
            await app.AnswerRdpCertificateAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }

        // A person switches to the other app while the desktop connects. Until
        // the notice is up the test leaves shh alone: a UI Automation call lets
        // the app it reaches come to the front, and no person makes one.
        // On a desktop with other apps open (the build laptop, gate 678) a new
        // window of a background process can open under them: raise it without
        // activating it until the click point is its own.
        Point target = Center(otherWindow);
        var point = new NativePoint { X = (int)Math.Round(target.X), Y = (int)Math.Round(target.Y) };
        try
        {
            await AppDriver.WaitAsync(
                () =>
                {
                    _ = SetWindowPos(other.Handle, 0 /* HWND_TOP */, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                    return GetAncestor(WindowFromPoint(point), GaRoot) == other.Handle;
                },
                Short,
                "the other app under the click point");
            await RealInput.ClickAsync(otherWindow, IntPtr.Zero);
            await AppDriver.WaitAsync(() => GetForegroundWindow() == other.Handle, Short, "the other app in front");
        }
        catch (TimeoutException ex)
        {
            throw new AssertFailedException(
                $"{ex.Message}; at the click point {Describe(GetAncestor(WindowFromPoint(point), GaRoot))}, in front {Describe(GetForegroundWindow())}", ex);
        }
        await Task.Delay(8000); // negative window: the connection, its notice, and anything that would raise it
        Assert.IsTrue(app.IsShown("ConfirmText"), "the clipboard notice");
        StringAssert.Contains(app.Text("ConfirmText"), "clipboard shared with");
        IntPtr card = WindowOf(app.Get("ConfirmText"));
        Assert.AreNotEqual(main, card, "the notice has a window of its own");
        string order = Order(main, other.Handle, card);
        Assert.IsTrue(IsAbove(other.Handle, card), $"the notice stays behind the app in front: {order}");
        Assert.IsTrue(IsAbove(card, main), $"the notice is above shh's own window: {order}");
    }

    /// <summary>The clipboard notice stays answered after a run that connected to no remote desktop.</summary>
    [TestMethod]
    public async Task The_clipboard_notice_stays_answered_after_a_run_without_rdp()
    {
        await using (AppDriver app = await StartAsync())
        {
            Assert.IsTrue(WindowPlacement.Load(Path.Combine(_directory, "window.json"))!.RdpClipboardNoticed, "answered before this run");
            app.Close();
            await AppDriver.WaitAsync(() => app.HasExited, Short, "the window to close");
        }

        Assert.IsTrue(WindowPlacement.Load(Path.Combine(_directory, "window.json"))!.RdpClipboardNoticed, "still answered after it");
    }

    /// <summary>The visible windows from the top down to shh's own, and which has the front.</summary>
    private static string Order(IntPtr main, IntPtr other, IntPtr card)
    {
        var names = new List<string>();
        for (IntPtr walk = main; walk != IntPtr.Zero; walk = GetWindow(walk, 3))
        {
            if (AppDriver.IsWindowVisible(walk))
            {
                string name = walk == main ? "shh" : walk == other ? "other" : walk == card ? "card" : $"0x{walk:X}";
                bool topmost = (GetWindowLongPtr(walk, -20).ToInt64() & 8) != 0;
                string owner = GetWindow(walk, 4) == main ? "(shh's)" : string.Empty;
                names.Insert(0, $"{name}{owner}{(topmost ? "!" : string.Empty)}{(walk == GetForegroundWindow() ? "*" : string.Empty)}");
            }
        }

        return string.Join(" > ", names);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    private static IntPtr WindowOf(AutomationElement element)
    {
        AutomationElement? walk = element;
        while (walk is not null && walk.Current.NativeWindowHandle == 0)
        {
            walk = TreeWalker.RawViewWalker.GetParent(walk);
        }

        return new IntPtr(walk?.Current.NativeWindowHandle ?? 0);
    }

    /// <summary>Whether <paramref name="upper"/> is above <paramref name="lower"/> in the z-order.</summary>
    private static bool IsAbove(IntPtr upper, IntPtr lower)
    {
        const uint previous = 3;
        for (IntPtr walk = GetWindow(lower, previous); walk != IntPtr.Zero; walk = GetWindow(walk, previous))
        {
            if (walk == upper)
            {
                return true;
            }
        }

        return false;
    }

    private const uint SwpNoSize = 0x1;
    private const uint SwpNoMove = 0x2;

    /// <summary>A window for a failure message: its class and its process.</summary>
    private static string Describe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return "no window";
        }

        var name = new char[256];
        int length = GetClassName(hwnd, name, name.Length);
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        string process;
        try
        {
            using var owner = System.Diagnostics.Process.GetProcessById((int)pid);
            process = owner.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            process = $"pid {pid}";
        }

        return $"0x{hwnd:X} '{new string(name, 0, Math.Max(length, 0))}' of {process}";
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int count);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>A plain window of the test's own process: "Chrome".</summary>
    private sealed class OtherApp : IDisposable
    {
        private readonly Thread _thread;

        // Disposed only after the window thread has ended: a late Set after the
        // 10 s timeout must not throw on that thread and end the test host.
        private readonly ManualResetEventSlim _ready = new();
        private Dispatcher? _dispatcher;
        private Exception? _failed;

        public OtherApp()
        {
            _thread = new Thread(() =>
            {
                try
                {
                    // At the screen's right edge, clear of shh's centred window.
                    var window = new Window { Title = "another app", Left = SystemParameters.WorkArea.Right - 280, Top = 300, Width = 260, Height = 300 };
                    window.Show();
                    Handle = new WindowInteropHelper(window).Handle;

                    _dispatcher = Dispatcher.CurrentDispatcher;
                    _ = _dispatcher.BeginInvoke(_ready.Set);
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    // Caught here, reported by the test: an exception left on a
                    // background thread ends the test host (vetting M-21).
                    _failed = ex;
                    _ready.Set();
                }
            }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            Assert.IsTrue(_ready.Wait(TimeSpan.FromSeconds(10)), "the other app's window is ready");
            Assert.IsNull(_failed, $"the other app's window opened: {_failed}");
        }

        public IntPtr Handle { get; private set; }

        public void Dispose()
        {
            _dispatcher?.InvokeShutdown();
            if (_thread.Join(TimeSpan.FromSeconds(5)))
            {
                _ready.Dispose();
            }
        }
    }
}
