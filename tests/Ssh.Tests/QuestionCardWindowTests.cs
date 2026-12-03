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
    /// The user, 2026-12-03: the clipboard notice lay over Chrome. A question
    /// asked while another app is in front stays behind that app, and above
    /// shh's own window.
    /// </summary>
    [TestMethod]
    [TestCategory("RealInput")]
    public async Task A_question_stays_behind_another_app_in_front()
    {
        RealInput.SkipUnlessAvailable();
        File.WriteAllText(Path.Combine(_directory, "known_hosts"), KnownHostLine());
        File.WriteAllText(Path.Combine(_directory, "sessions.json"), OneSession("one", "sshtest", "key", Out("client_ed25519")));
        await using AppDriver app = await StartAsync();
        await app.OpenSavedAsync("one");
        await AppDriver.WaitAsync(() => app.Text("StatusLine").StartsWith("connected", StringComparison.Ordinal), Short, "the session connects");
        IntPtr main = new(app.Window.Current.NativeWindowHandle);

        using var other = new OtherApp();
        await RealInput.ClickAsync(AutomationElement.FromHandle(other.Handle), IntPtr.Zero); // as a person switching to it
        await AppDriver.WaitAsync(() => GetForegroundWindow() == other.Handle, Short, "the other app's window in front");
        await AppDriver.WaitAsync(() => IsAbove(other.Handle, main), Short, "the other app above shh");

        AppDriver.Click(app.CloseTabButtons()[0]);
        await AppDriver.WaitAsync(() => app.IsShown("ConfirmText"), Short, "the close question");
        string early = Order(main, other.Handle, WindowOf(app.Get("ConfirmText")));
        await Task.Delay(500); // negative window: the card must not come to the front a moment later either
        IntPtr card = WindowOf(app.Get("ConfirmText"));
        Assert.AreNotEqual(main, card, "the card has a window of its own");
        Assert.IsTrue(IsAbove(other.Handle, card), $"the question stays behind the app in front; at first {early}; then {Order(main, other.Handle, card)}");
        Assert.IsTrue(IsAbove(card, main), "the question is above shh's own window");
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>A plain window of the test's own process: "Chrome".</summary>
    private sealed class OtherApp : IDisposable
    {
        private readonly Thread _thread;
        private Dispatcher? _dispatcher;

        public OtherApp()
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                // Topmost only until it is shown: it must be clickable above shh.
                var window = new Window { Title = "another app", Width = 600, Height = 400, WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
                window.Show();
                window.Topmost = false;
                Handle = new WindowInteropHelper(window).Handle;

                _dispatcher = Dispatcher.CurrentDispatcher;
                _ = _dispatcher.BeginInvoke(ready.Set);
                Dispatcher.Run();
            }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
        }

        public IntPtr Handle { get; private set; }

        public void Dispose()
        {
            _dispatcher?.InvokeShutdown();
            _ = _thread.Join(TimeSpan.FromSeconds(5));
        }
    }
}
