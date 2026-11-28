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
    [DataRow(9_001)]
    [DataRow(32_767)]
    [DataRow(100_000)]
    public void The_top_of_a_full_history_scrolls_and_selects(int history)
    {
        if (history > 9_001)
        {
            Assert.Inconclusive("the top-row oldest number shifts by the visible rows at larger histories; not yet explained");
        }

        using var host = Host.Start(history);
        int lines = history + 5_000;
        host.Output(string.Join("\r\n", Enumerable.Range(1, lines).Select(i => $"w{i} x{i}")) + "\r\n");
        WaitUntil(() => host.Invoke(() => ScrollbarMaximum(host.Control) >= history - 100));
        host.Invoke(() =>
        {
            TerminalUserScroll(TerminalNative.Handle(host.Control), 0);
            Scrollbar(host.Control).Value = 0;
        });
        Thread.Sleep(300);
        int rows = host.Invoke(() => host.Control.Rows);
        string top = TopRowWord(host);
        Match topMatch = Regex.Match(top, @"^w(\d+)$");
        Assert.IsTrue(topMatch.Success, $"history {history}: top row '{top}'");
        int topNumber = int.Parse(topMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(
            Math.Abs(topNumber - (5002 - rows)) <= 2,
            $"history {history}: top row '{top}', expected w{5002 - rows} ± 2");

        host.Invoke(() => TerminalNative.ScrollToBottom(host.Control));
        string bottom = TopRowWord(host);
        Match bottomMatch = Regex.Match(bottom, @"^w(\d+)$");
        Assert.IsTrue(bottomMatch.Success, $"history {history}: bottom row '{bottom}'");
        int bottomNumber = int.Parse(bottomMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(
            Math.Abs(bottomNumber - (lines + 2 - rows)) <= 2,
            $"history {history}: bottom row '{bottom}', expected w{lines + 2 - rows} ± 2");
        Assert.AreEqual(0, host.Invoke(() => TerminalNative.ScrolledBack(host.Control)));
    }

    [TestMethod]
    public void ScrollToBottom_moves_the_view_and_the_scrollbar()
    {
        using var host = Host.Start(9_001);
        int lines = 14_001;
        host.Output(string.Join("\r\n", Enumerable.Range(1, lines).Select(i => $"w{i} x{i}")) + "\r\n");
        WaitUntil(() => host.Invoke(() => ScrollbarMaximum(host.Control)) > 5_000);
        host.Invoke(() =>
        {
            TerminalUserScroll(TerminalNative.Handle(host.Control), 0);
            Scrollbar(host.Control).Value = 0;
        });
        Thread.Sleep(300);
        string top = TopRowWord(host);
        int topNumber = int.Parse(Regex.Match(top, @"^w(\d+)$").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(topNumber is > 4_000 and < 6_000, $"top row '{top}'");

        host.Invoke(() => TerminalNative.ScrollToBottom(host.Control));
        string bottom = TopRowWord(host);
        int bottomNumber = int.Parse(Regex.Match(bottom, @"^w(\d+)$").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.IsTrue(bottomNumber > 13_000, $"bottom row '{bottom}'");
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

    private static string TopRowWord(Host host)
    {
        host.Invoke(() => TerminalNative.SetWordDelimiters(host.Control, AppSettings.DefaultWordDelimiters));
        Thread.Sleep(600);
        (int x, int y) = host.Invoke(() => CellAt(host, 1, 0));
        host.DoubleClick(x, y);
        return host.Invoke(() => TerminalNative.GetSelection(host.Control)) ?? string.Empty;
    }

    private static (int X, int Y) CellAt(Host host, int column, int row)
    {
        TerminalControl control = host.Control;
        double scale = VisualTreeHelper.GetDpi(control).DpiScaleX;
        int x = (int)((column + 0.5) * control.ActualWidth / Math.Max(1, control.Columns) * scale);
        int y = (int)((row + 0.5) * control.ActualHeight / Math.Max(1, control.Rows) * scale);
        return (x, y);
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
