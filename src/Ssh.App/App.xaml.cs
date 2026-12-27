using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ssh.App;

public partial class App : Application, IDisposable
{
    private SingleInstance? _instance;

    /// <summary>
    /// The first JSON text of each kind costs a tenth of a second in all, however small it is: that goes to another thread
    /// while this one starts WPF. No file is read, since a second start hands over without reading any (B-6).
    /// </summary>
    static App() => _ = Task.Run(() =>
    {
        try
        {
            AppSettings.Warm();
            SavedSessionStore.Warm();
        }
        catch (Exception)
        {
            // Only a head start: the real reads do without it and say what is wrong.
        }
    });

    /// <summary>The window a handed-over second start opens its arguments in.</summary>
    private MainWindow? _window;

    /// <summary>The test seam's poll for its theme file (WindowsLook.SeamPath); null without the seam.</summary>
    private DispatcherTimer? _themePoll;

    /// <summary>Handoffs that arrived before the window existed.</summary>
    private readonly List<string[]> _pendingHandoffs = [];

    private bool OnHandoff(string[] args)
    {
        MainWindow? fallback;
        lock (_pendingHandoffs)
        {
            fallback = _window;
            if (fallback is null)
            {
                _pendingHandoffs.Add(args);
                return true;
            }
        }

        // The window activated last (PLAN.md 7.2), resolved on the UI thread when it runs.
        // With no window registered the app is closing: the other start opens its own.
        return Dispatcher.Invoke(() =>
        {
            MainWindow? last = AppWindows.Last;
            last?.Handoff(args);
            return last is not null;
        });
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>
    /// Windows is ending the session (logoff, restart): close as a confirmed
    /// close does, so the close question asks nothing, tabs are recorded, the
    /// window is saved and every tab is disposed (B-1).
    /// </summary>
    private static void EndWithSession()
    {
        Ssh.App.MainWindow.QuitAll(sessionEnd: true);
        long closed = Stopwatch.GetTimestamp();
        SessionView.FinishForwardWrites(); // Windows may not wait for OnExit
        RunMark.End();
        SessionLog.WaitForEnds(); // after the mark: Windows may not wait for a folder that is gone
        FileView.WaitForEnds(TimeSpan.FromSeconds(3) - Stopwatch.GetElapsedTime(closed)); // Windows gives about 5 s in all
        Current.Shutdown();
    }

    /// <summary>Only when <see cref="WaitForSessionEnd"/> found no window to hear it on: WPF's own way, at the question already.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        EndWithSession();
    }

    /// <summary>
    /// WPF ends the app when Windows only asks whether the session may end, and another program can still stop it. Its
    /// hidden window, which hears the question, answers yes here, and the app ends when Windows says that the session does.
    /// </summary>
    private static void WaitForSessionEnd()
    {
        // After ordinary programs (0x280): an editor's last save of a server file is still seen.
        _ = SetProcessShutdownParameters(0x200, 0);
        _ = EnumThreadWindows(
            GetCurrentThreadId(),
            static (hwnd, unused) =>
            {
                char[] name = new char[16];
                if (GetClassNameW(hwnd, name, name.Length) > 0 && new string(name).StartsWith("HwndWrapper[", StringComparison.Ordinal) &&
                    System.Windows.Interop.HwndSource.FromHwnd(hwnd) is null)
                {
                    _ = SetWindowSubclass(hwnd, s_sessionEnd, 1, 0);
                }

                return true;
            },
            0);
    }

    private static readonly SubclassProc s_sessionEnd = static (hwnd, message, wParam, lParam, id, unused) =>
    {
        const uint destroyed = 0x0082, asks = 0x0011, ends = 0x0016; // WM_NCDESTROY, WM_QUERYENDSESSION, WM_ENDSESSION
        switch (message)
        {
            case asks:
                return 1;
            case ends when wParam != 0:
                EndWithSession();
                return 0;
            case destroyed:
                _ = RemoveWindowSubclass(hwnd, s_sessionEnd!, id);
                break;
            default:
                break;
        }

        return DefSubclassProc(hwnd, message, wParam, lParam);
    };

    private delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data);

    private delegate bool ThreadWindowProc(nint hwnd, nint parameter);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessShutdownParameters(uint level, uint flags);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, ThreadWindowProc callback, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, [Out] char[] name, int length);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);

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
        WaitForSessionEnd();
        base.OnStartup(e);

        // The handlers go in before anything else that could fault, so a fault
        // in the handoff below is reported (round 2's B-7), not lost.
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            ReportAndExit(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => ReportAndExit(args.ExceptionObject as Exception);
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
        string[] switches = CommandLine.Switches(e.Args);
        if (switches.Contains("--after-update", StringComparer.Ordinal))
        {
            // Restart Now started this copy while the old window closes: wait
            // for it to go rather than hand this start to it (PLAN.md Updates).
            // It goes once it hears that this copy runs.
            UpdateSwap.SayRunning();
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
        AppFolders.Choose(); // before anything reads or writes one of the app's files
        RunMark.Begin(SingleInstance.DefaultName());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RunMark.End(); // a crash in managed code, which has its report, comes here too

        _ = SetCurrentProcessExplicitAppUserModelID(JumpListBuilder.AppId);

        _ = Task.Run(LocalShell.NoteEnvironment); // now, or a change to Windows' own would count as the app's

        // Edit copies older than a week go; one still in use waits for the next
        // start (PLAN.md 7.1). Off the window's thread, so the first paint does
        // not wait for the walk (B-6).
        // The copies on the unsent list must still be there when the start's
        // notice offers Open Folder (review F023); what it told of is as good as
        // new (UnsentEditStore.Told), so the list may be read before or after it.
        // While it cannot be read, any copy may be on it: none goes this time.
        _ = Task.Run(() =>
        {
            if (UnsentEditStore.TryRead()?.Select(edit => edit.Copy).ToArray() is { } unsent)
            {
                ServerEdits.CleanOld(ServerEdits.Root, TimeSpan.FromDays(7), unsent);
            }

            ServerEdits.CleanOld(FileView.ViewRoot, TimeSpan.FromDays(7));
            OldFolders.Tidy();
        });

        AppSettings settings = AppSettings.Load();
        _ = LogSweep.SweepAsync(settings.EffectiveLogFolder, settings.LogKeepDays);
        settings.ApplyInterfaceFont();
        settings.ApplyTabFont();
        settings.ApplyTheme();
        if (WindowsLook.SeamPath is { } seam)
        {
            // The test seam: poll its file (as RdpKeyRouting's seam does) and
            // re-apply when its write time moves; a failed read keeps the last
            // look, and a changed write time retries.
            _themePoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _themePoll.Tick += (_, _) =>
            {
                if (File.GetLastWriteTimeUtc(seam) != WindowsLook.SeamWriteUtc)
                {
                    AppSettings.Current.ApplyTheme();
                }
            };
            _themePoll.Start();
        }
        else
        {
            // Windows' own events: every preference change re-applies; Apply raises
            // only when a colour differs. ImmersiveColorSet arrives as General,
            // SPI_SETHIGHCONTRAST as Accessibility and WM_SYSCOLORCHANGE as Color:
            // all three re-apply.
            SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(() => AppSettings.Current.ApplyTheme());
        }

        NetworkBack.Listen();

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
        for (int i = 0; i + 1 < switches.Length; i++)
        {
            switch (switches[i])
            {
                case "--screenshot":
                    screenshot = switches[++i];
                    break;
                case "--size":
                    string[] parts = switches[++i].Split('x');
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
            WindowPlacement.Put(window, WindowPlacement.OnScreens(saved));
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
        window.Show();
        StartupTrace.Mark("show-returned");

        string[][] queued;
        lock (_pendingHandoffs)
        {
            _window = window;
            queued = [.. _pendingHandoffs];
            _pendingHandoffs.Clear();
        }

        // Handoffs that arrived while the window was being made, in order.
        foreach (string[] args in queued)
        {
            (AppWindows.Last ?? window).Handoff(args);
        }
        _ = Task.Run(() => UnpackedCopies.Clean(AppContext.BaseDirectory, DateTime.UtcNow));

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

    /// <summary>The app fails (PLAN.md, When the app fails): whatever a step here throws, the report and the exit still come.</summary>
    private static void ReportAndExit(Exception? exception)
    {
        FlushTabsBeforeCrash();
        ListUnsentEditsBeforeCrash();
        if (exception is not null)
        {
            try
            {
                _ = CrashReport.Write(exception);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                RunMark.Leave();
            }
        }

        Environment.Exit(3);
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
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
        }
    }

    /// <summary>
    /// Lists every open file tab's unsent edits for the next start (PLAN.md
    /// 7.1), as logoff does. The AppDomain handler may run on another thread
    /// while a window changes its tabs: only <c>TabInfos</c>, <c>TabInfo.View</c>
    /// and <c>FileView.UnsentEdits</c> are read, and a lost race adds nothing.
    /// </summary>
    private static void ListUnsentEditsBeforeCrash()
    {
        try
        {
            UnsentEdit[] edits =
            [
                .. AppWindows.All
                    .SelectMany(window => window.TabInfos.Select(info => info.View).OfType<FileView>())
                    .SelectMany(view => view.UnsentEdits),
            ];
            UnsentEditStore.Add(edits);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A crash handler must never throw: the report is still written.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        long closed = Stopwatch.GetTimestamp();
        SessionView.FinishForwardWrites();
        SessionLog.WaitForEnds();
        Dispose();
        base.OnExit(e);
        UpdateSwap.SeeItUp(); // after an update, and the lock is free for the new copy

        // Last: with the lock free, a start meanwhile opens its own window. The mark goes first, as the PC may be shut down now.
        RunMark.End();
        FileView.WaitForEnds(TimeSpan.FromSeconds(5) - Stopwatch.GetElapsedTime(closed));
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
