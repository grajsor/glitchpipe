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

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupTrace.Mark("on-startup");
        base.OnStartup(e);

        // Edit copies older than a week go; one still in use waits for the next start (PLAN.md 7.1).
        ServerEdits.CleanOld(ServerEdits.Root, TimeSpan.FromDays(7));
        ServerEdits.CleanOld(FileView.ViewRoot, TimeSpan.FromDays(7));
        _ = SetCurrentProcessExplicitAppUserModelID(JumpListBuilder.AppId);
        DispatcherUnhandledException += (_, args) =>
        {
            FlushTabsBeforeCrash();
            _ = CrashReport.Write(args.Exception);
            args.Handled = true;
            Environment.Exit(3);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            FlushTabsBeforeCrash();
            if (args.ExceptionObject is Exception exception)
            {
                _ = CrashReport.Write(exception);
            }

            Environment.Exit(3);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _ = CrashReport.Write(args.Exception);
            args.SetObserved();
        };
        AppSettings settings = AppSettings.Load();
        _ = LogSweep.SweepAsync(settings.EffectiveLogFolder, settings.LogKeepDays);
        settings.ApplyInterfaceFont();
        settings.ApplyTabFont();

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

        _instance = new SingleInstance();
        if (!_instance.IsFirst)
        {
            if (SingleInstance.TrySend(e.Args, TimeSpan.FromSeconds(5)))
            {
                Shutdown();
                return;
            }

            // The first copy is not listening: this one starts as a normal window.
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
            WindowPlacement placement = WindowPlacement.Clamp(saved, virtualScreen, SystemParameters.WorkArea);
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
            PlaceOnPrimaryWorkArea(window);
        }

        StartupTrace.Mark("show-called");
        window.Show();
        StartupTrace.Mark("show-returned");

        if (_instance.IsFirst)
        {
            _instance.Listen(args => Dispatcher.Invoke(() => window.Handoff(args)));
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
