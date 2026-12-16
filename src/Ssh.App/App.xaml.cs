using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Ssh.App;

public partial class App : Application, IDisposable
{
    private SingleInstance? _instance;

    /// <summary>The window a handed-over second start opens its arguments in.</summary>
    private MainWindow? _window;

    /// <summary>Handoffs that arrived before the window existed.</summary>
    private readonly List<string[]> _pendingHandoffs = [];

    private void OnHandoff(string[] args)
    {
        MainWindow? window;
        lock (_pendingHandoffs)
        {
            window = _window;
            if (window is null)
            {
                _pendingHandoffs.Add(args);
                return;
            }
        }

        Dispatcher.Invoke(() => window.Handoff(args));
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>
    /// Windows is ending the session (logoff, restart): close as a confirmed
    /// close does, so the close question asks nothing, tabs are recorded, the
    /// window is saved and every tab is disposed (B-1).
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (MainWindow is Ssh.App.MainWindow window)
        {
            window.CloseForSessionEnd();
        }
    }

    /// <summary>The thread pool's minimum worker threads (PLAN.md 3.6).</summary>
    internal const int MinWorkerThreads = 64;

    /// <summary>
    /// Lets many connections start at once (PLAN.md 3.6). An SSH connect blocks
    /// a pool thread and each connection needs more for its reads; past the
    /// default minimum (one per core) .NET adds threads only slowly, so ten
    /// startup sessions took 2.7 s where one takes 0.4 s (0.8 s with this,
    /// measured on the build VM, 2026-12-13). Threads are still made only when
    /// needed; the minimum only removes the wait before each new one.
    /// </summary>
    private static void RaiseThreadPoolMinimum()
    {
        ThreadPool.GetMinThreads(out int workers, out int completionPorts);
        if (workers < MinWorkerThreads)
        {
            _ = ThreadPool.SetMinThreads(MinWorkerThreads, completionPorts);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupTrace.Mark("on-startup");
        RaiseThreadPoolMinimum();
        base.OnStartup(e);

        // The handlers go in before anything else that could fault, so a fault
        // in the handoff below is reported (round 2's B-7), not lost.
        DispatcherUnhandledException += (_, args) =>
        {
            FlushTabsBeforeCrash();
            try
            {
                _ = CrashReport.Write(args.Exception);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A report that cannot be written must not throw out of a handler.
            }

            args.Handled = true;
            Environment.Exit(3);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            FlushTabsBeforeCrash();
            if (args.ExceptionObject is Exception exception)
            {
                try
                {
                    _ = CrashReport.Write(exception);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // A report that cannot be written must not throw out of a handler.
                }
            }

            Environment.Exit(3);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            // A task's fault is a report, not a crash: the notice at the next
            // start reads crash reports only (vetting B-7).
            try
            {
                _ = CrashReport.WriteFault(args.Exception);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A report that cannot be written must not throw out of a handler.
            }

            args.SetObserved();
        };

        // A second start hands its arguments over before any housekeeping of
        // its own: no settings load, no log sweep, no edit-folder walk (B-6,
        // J-5). Only the copy that stays does the work below.
        _instance = new SingleInstance();
        if (e.Args.Contains("--after-update", StringComparer.Ordinal))
        {
            // Restart Now started this copy while the old window closes: wait
            // for it to go rather than hand this start to it (PLAN.md Updates).
            _ = _instance.WaitToBeFirst(TimeSpan.FromSeconds(30));
        }

        if (SingleInstance.HandsOver(_instance.IsFirst, e.Args) && SingleInstance.TrySend(e.Args, TimeSpan.FromSeconds(5)))
        {
            Shutdown();
            return;
        }

        // Right after the mutex, not after the window: a second start of a
        // slow cold start then hands over instead of opening two windows
        // (vetting B-5). Arguments that arrive before the window exists wait.
        // A copy that is not first (an update restart that timed out, or a
        // handoff nobody answered) opens its own window and takes the lock and
        // the pipe once the copy holding them ends.
        _instance.Listen(OnHandoff);

        _ = SetCurrentProcessExplicitAppUserModelID(JumpListBuilder.AppId);

        // Edit copies older than a week go; one still in use waits for the next
        // start (PLAN.md 7.1). Off the window's thread, so the first paint does
        // not wait for the walk (B-6).
        _ = Task.Run(() =>
        {
            ServerEdits.CleanOld(ServerEdits.Root, TimeSpan.FromDays(7));
            ServerEdits.CleanOld(FileView.ViewRoot, TimeSpan.FromDays(7));
        });

        AppSettings settings = AppSettings.Load();
        _ = LogSweep.SweepAsync(settings.EffectiveLogFolder, settings.LogKeepDays);
        settings.ApplyInterfaceFont();
        settings.ApplyTabFont();
        settings.ApplyWindowColours();

        if (Environment.GetEnvironmentVariable("SSH_TRACE_BINDINGS") is { Length: > 0 } tracePath)
        {
            System.Diagnostics.PresentationTraceSources.Refresh();
            var writer = new StreamWriter(tracePath, append: false) { AutoFlush = true };
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(
                new System.Diagnostics.TextWriterTraceListener(writer));
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level =
                System.Diagnostics.SourceLevels.Warning;
        }

        string? screenshot = null;
        (double Width, double Height)? size = null;
        for (int i = 0; i + 1 < e.Args.Length; i++)
        {
            switch (e.Args[i])
            {
                case "--screenshot":
                    screenshot = e.Args[++i];
                    break;
                case "--size":
                    string[] parts = e.Args[++i].Split('x');
                    if (parts.Length == 2 &&
                        double.TryParse(parts[0], CultureInfo.InvariantCulture, out double w) &&
                        double.TryParse(parts[1], CultureInfo.InvariantCulture, out double h))
                    {
                        size = (w, h);
                    }

                    break;
            }
        }

        // With the key trace on, every queued operation at Input or lower that
        // waited 200 ms or more adds a `stall` line to the same file, so a slow
        // nightly can say how much test time goes to stalled UI work and where
        // (nightly 249). Without SSH_KEY_TRACE nothing is installed.
        if (Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } keyTrace)
        {
            DispatcherStallTrace.Install(Dispatcher, keyTrace);

            // And each second, how much of the UI thread went to answering UI
            // Automation and to top-level dispatcher operations (nightly 257).
            UiLoadTrace.Install(Dispatcher, keyTrace);
        }

        ParsedCommandLine commandLine = CommandLine.Parse(
            e.Args,
            name =>
            {
                SavedSessionLoadResult loaded = SavedSessionStore.Shared.Read();
                return loaded.Sessions.FirstOrDefault(session =>
                    string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
            });
        StartupTrace.Mark("before-window");
        var window = new MainWindow(commandLine.Targets);
        StartupTrace.Mark("window-built");
        window.StartupCommand = commandLine;
        MainWindow = window;
        if (size is { } s)
        {
            window.Width = s.Width;
            window.Height = s.Height;
            PlaceOnPrimaryWorkArea(window);
        }
        else if (WindowPlacement.Load() is { } saved)
        {
            var virtualScreen = new Rect(
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight);
            WindowPlacement placement = WindowPlacement.Clamp(saved, virtualScreen, SystemParameters.WorkArea, MonitorWorkAreas());
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = placement.Left;
            window.Top = placement.Top;
            window.Width = placement.Width;
            window.Height = placement.Height;
            if (placement.Maximized)
            {
                window.WindowState = WindowState.Maximized;
            }
        }
        else
        {
            // The default size, fitted to a smaller primary work area (PLAN.md).
            WindowPlacement fitted = WindowPlacement.Centered(SystemParameters.WorkArea);
            window.Width = fitted.Width;
            window.Height = fitted.Height;
            PlaceOnPrimaryWorkArea(window);
        }

        StartupTrace.Mark("show-called");
        string[][] queued;
        lock (_pendingHandoffs)
        {
            _window = window;
            queued = [.. _pendingHandoffs];
            _pendingHandoffs.Clear();
        }

        window.Show();
        StartupTrace.Mark("show-returned");

        // Handoffs that arrived while the window was being made, in order.
        foreach (string[] args in queued)
        {
            window.Handoff(args);
        }
        _ = Task.Run(() => UnpackedCopies.Clean(AppContext.BaseDirectory, DateTime.UtcNow));

        // The window's constructor has read the newest report for the notice;
        // older ones go to the Recycle Bin (PLAN.md 7).
        _ = Task.Run(() => CrashReport.RemoveOld(TimeSpan.FromDays(30)));

        // Test seam: fail on purpose after the window is up (TOOLING.md).
        if (Environment.GetEnvironmentVariable("SSH_TEST_CRASH") is { Length: > 0 } crashMode)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                switch (crashMode)
                {
                    case "task":
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                throw new InvalidOperationException("test crash (task)");
                            }
                            catch (Exception ex)
                            {
                                _ = CrashReport.Write(ex);
                            }
                        });
                        break;

                    case "thread":
                        new Thread(() => throw new InvalidOperationException("test crash (thread)"))
                        {
                            IsBackground = false,
                        }.Start();
                        break;

                    default:
                        throw new InvalidOperationException("test crash (ui)");
                }
            };
            timer.Start();
        }

        // Diagnostic hook used by the phase checks: render the window to a PNG
        // and exit. It never runs in normal use.
        if (screenshot is not null)
        {
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                Capture(window, screenshot);
                Shutdown();
            });
        }
    }

    /// <summary>
    /// Every monitor's work area in DIPs at the system DPI, the unit of
    /// <see cref="SystemParameters.WorkArea"/>; empty when Windows does not say.
    /// </summary>
    private static List<Rect> MonitorWorkAreas()
    {
        var areas = new List<Rect>();
        double scale = GetDpiForSystem() / 96.0;
        if (scale <= 0)
        {
            return areas;
        }

        _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                areas.Add(new Rect(
                    info.Work.Left / scale,
                    info.Work.Top / scale,
                    (info.Work.Right - info.Work.Left) / scale,
                    (info.Work.Bottom - info.Work.Top) / scale));
            }

            return true;
        }, IntPtr.Zero);
        return areas;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private static void PlaceOnPrimaryWorkArea(Window window)
    {
        // CenterScreen follows the monitor under the pointer. On a narrow
        // portrait monitor, a 1280-DIP window can be wider than that monitor
        // and end up almost entirely off-screen. Start on the primary work
        // area instead; the user can move it afterwards.
        Rect work = SystemParameters.WorkArea;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = work.Left + Math.Max(0, (work.Width - window.Width) / 2);
        window.Top = work.Top + Math.Max(0, (work.Height - window.Height) / 2);
    }

    /// <summary>
    /// The last tabs.json write runs on a background task; a crash ends the
    /// process before it can finish, so the report and the next start would see
    /// fewer tabs. The crash report still gets written if the flush fails.
    /// </summary>
    private static void FlushTabsBeforeCrash()
    {
        try
        {
            LastTabs.Flush();
        }
        catch (IOException)
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    public void Dispose()
    {
        _instance?.Dispose();
        _instance = null;
        GC.SuppressFinalize(this);
    }

    private static void Capture(Window window, string path)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        int width = (int)Math.Round(window.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Round(window.ActualHeight * dpi.DpiScaleY);
        var bitmap = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(window);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
    }
}
