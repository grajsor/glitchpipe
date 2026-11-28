using System.Diagnostics;
using System.IO;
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
        Thread.Sleep(600);
        host.DoubleClick(x, y);
        Assert.AreEqual("gamma", host.Invoke(() => TerminalNative.GetSelection(host.Control)));
        Assert.AreEqual("gamma", host.Invoke(() => TerminalNative.GetSelection(host.Control)));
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
        host.Output(string.Join("\r\n", Enumerable.Repeat(new string('x', 120), history + 30)) + "\r\n");
        Thread.Sleep(2_000);
        long full = Process.GetCurrentProcess().PrivateMemorySize64;
        TestContext.WriteLine(
            $"history {history}: empty +{(empty - start) / (1024.0 * 1024):0.0} MB, full +{(full - start) / (1024.0 * 1024):0.0} MB");
    }

    [TestMethod]
    public void ScrollToBottom_moves_the_view_and_the_scrollbar()
    {
        using var host = Host.Start(9_001);
        host.Output(string.Join("\r\n", Enumerable.Range(1, 3_000)) + "\r\n");
        WaitUntil(() => host.Invoke(() => host.Control.Columns) > 0);
        host.Invoke(() =>
        {
            TerminalUserScroll(TerminalNative.Handle(host.Control), 0);
            ScrollBar bar = (ScrollBar)typeof(TerminalControl)
                .GetField("scrollbar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(host.Control)!;
            bar.Value = 0;
        });
        Assert.IsTrue(host.Invoke(() => TerminalNative.ScrolledBack(host.Control)) > 0, "scrolled back");
        host.Invoke(() => TerminalNative.ScrollToBottom(host.Control));
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.ScrolledBack(host.Control)), "at the bottom");
    }

    [TestMethod]
    public void SetSnapOnInput_accepts_both()
    {
        using var host = Host.Start(9_001);
        Assert.IsTrue(host.Invoke(() => TerminalNative.SetSnapOnInput(host.Control, true)));
        Assert.IsTrue(host.Invoke(() => TerminalNative.SetSnapOnInput(host.Control, false)));
    }

    [DllImport("Microsoft.Terminal.Control.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern void TerminalUserScroll(IntPtr terminal, int viewTop);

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

            public void Raise(string text) => TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(text));

            public void Start()
            {
            }

            public void WriteInput(string data)
            {
            }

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
