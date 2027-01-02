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
    /// The first JSON text of each kind costs a tenth of a second, so another thread pays it while WPF starts. No file
    /// is read: a second start hands over without reading any.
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
            // Only a head start: the real reads report what is wrong.
        }
    });

    /// <summary>Handed-over second starts open in this window.</summary>
    private MainWindow? _window;

    /// <summary>The test seam's poll for its theme file (WindowsLook.SeamPath); null without the seam.</summary>
    private DispatcherTimer? _themePoll;

    /// <summary>Handoffs from before the window existed.</summary>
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

        // The window activated last (PLAN.md 7.2). With none registered the app is closing, and the other start opens
        // its own.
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
    /// Windows is ending the session (logoff, restart). This closes like a confirmed close: nothing is asked, tabs and
    /// window are saved, and every tab is disposed.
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

    /// <summary>Only when <see cref="WaitForSessionEnd"/> found no window: WPF's own way, which already acts on the question.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        EndWithSession();
    }

    /// <summary>
    /// WPF would end the app when Windows only asks to end the session, which another program can still stop. So WPF's
    /// hidden window answers yes here, and the app ends when the session does.
    /// </summary>
    private static void WaitForSessionEnd()
    {
        // The app is told after ordinary programs (0x280), so an editor's last save of a server file is still seen.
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
    /// Lets many connections start at once (PLAN.md 3.6). An SSH connect blocks a pool thread and needs more for its
    /// reads. Above the default minimum (one per core) .NET adds threads slowly: ten startup sessions took 2.7 s where
    /// one takes 0.4 s (0.8 s with this, on the build VM). Threads are still made only when needed.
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

        // First, so that a fault in the handoff below is reported too.
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            ReportAndExit(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => ReportAndExit(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            // A task's fault is reported but is no crash: the next start's notice reads crash reports only.
            try
            {
                _ = CrashReport.WriteFault(args.Exception);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A report that cannot be written must not throw out of the handler.
            }

            args.SetObserved();
        };

        // A second start hands over before it does any housekeeping of its own.
        _instance = new SingleInstance();
        string[] switches = CommandLine.Switches(e.Args);
        if (switches.Contains("--after-update", StringComparer.Ordinal))
        {
            // Restart Now started this copy: it waits for the old one to go (PLAN.md Updates), which happens once that
            // hears this one runs.
            UpdateSwap.SayRunning();
            _ = _instance.WaitToBeFirst(TimeSpan.FromSeconds(30));
        }

        if (SingleInstance.HandsOver(_instance.IsFirst, e.Args) && SingleInstance.TrySend(e.Args, TimeSpan.FromSeconds(5)))
        {
            Shutdown();
            return;
        }

        // Listen now, not after the window, or a second start during a slow cold start opens another window. Arguments
        // that come early wait.
        // A copy that is not first (update restart timed out, handoff unanswered) opens its own window and takes the
        // lock and pipe when their holder ends.
        _instance.Listen(OnHandoff);
        AppFolders.Choose(); // before any of the app's files is used
        RunMark.Begin(SingleInstance.DefaultName());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RunMark.End(); // also reached after a reported crash

        _ = SetCurrentProcessExplicitAppUserModelID(JumpListBuilder.AppId);

        _ = Task.Run(LocalShell.NoteEnvironment); // now, or Windows' own changes would count as the app's

        // Deletes edit copies older than a week; one in use waits for the next start (PLAN.md 7.1). Off the window's
        // thread, so the first paint does not wait.
        // Copies on the unsent list must survive for the notice's Open Folder. What it told of counts as new
        // (UnsentEditStore.Told), so the list may be read before or after it. While the list cannot be read, no edit
        // copy is deleted.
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
            // The test seam polls its file and re-applies when the write time changes. A failed read keeps the last
            // look and retries.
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
            // Every preference change re-applies, and Apply raises only when a colour differs. ImmersiveColorSet
            // arrives as General, SPI_SETHIGHCONTRAST as Accessibility, WM_SYSCOLORCHANGE as Color.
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

        // With SSH_KEY_TRACE, a queued UI operation at Input priority or lower that waited 200 ms or more adds a
        // `stall` line, to show where tests lose time.
        if (Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } keyTrace)
        {
            DispatcherStallTrace.Install(Dispatcher, keyTrace);

            // Also the UI thread's load from UI Automation and dispatcher work, each second.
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
            // The default size, fitted to the primary work area (PLAN.md).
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

        foreach (string[] args in queued)
        {
            (AppWindows.Last ?? window).Handoff(args);
        }
        _ = Task.Run(() => UnpackedCopies.Clean(AppContext.BaseDirectory, DateTime.UtcNow));

        // Test seam: fail on purpose after the window is up (TOOLING.md).
        if (Environment.GetEnvironmentVariable("SSH_TEST_CRASH") is { Length: > 0 } crashMode)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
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

                    case "action":
                        Faults.Watch(Task.FromException(new InvalidOperationException("test crash (action)")), "the test", window);
                        break;

                    default:
                        throw new InvalidOperationException("test crash (ui)");
                }
            };
            timer.Start();
        }

        // A diagnostic hook for phase checks, never used normally: render to a PNG and exit.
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
        // CenterScreen follows the pointer's monitor, and on a narrow portrait one a 1280-DIP window can end up mostly
        // off-screen. So start on the primary work area.
        Rect work = SystemParameters.WorkArea;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = work.Left + Math.Max(0, (work.Width - window.Width) / 2);
        window.Top = work.Top + Math.Max(0, (work.Height - window.Height) / 2);
    }

    /// <summary>PLAN.md, When the app fails: whatever a step throws, the report and the exit still come.</summary>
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
    /// The last tabs.json write runs in the background, and a crash would cut it off. A failed flush still leaves the
    /// crash report.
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
    /// Lists unsent edits for the next start (PLAN.md 7.1), as logoff does. This may run off the UI thread while a
    /// window changes its tabs, so it reads only <c>TabInfos</c>, <c>TabInfo.View</c> and <c>FileView.UnsentEdits</c>;
    /// a lost race adds nothing.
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
            // Never throw here: the report must still be written.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        long closed = Stopwatch.GetTimestamp();
        SessionView.FinishForwardWrites();
        SessionLog.WaitForEnds();
        SavedPasswords.WaitForLeft(TimeSpan.FromSeconds(30));
        Dispose();
        base.OnExit(e);
        UpdateSwap.SeeItUp(); // the lock is free for an update's new copy

        // Last: with the lock free, a new start opens its own window. The mark goes first, as the PC may be shutting
        // down.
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
