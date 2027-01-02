using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>
/// Drives the real GlitchPipe.exe for the acceptance tests. WPF controls go
/// through UI Automation patterns. The native terminal is read through its
/// UI Automation TextPattern and driven with window messages posted to its
/// own window: no SendInput, which only <see cref="RealInput"/> uses, on the
/// build machines. <see cref="BringToFront"/> does take the keyboard from the
/// window in front. The app gets a temporary known_hosts (recent.json is restored by
/// the tests).
/// </summary>
internal sealed partial class AppDriver : IAsyncDisposable
{
    private static int _traceCounter;

    private static readonly bool CountUia =
        Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_UIA") == "1";

    // Where the acceptance suite spends its time, for the test-speed work:
    // SSH_ACCEPTANCE_TIME=1 collects it, AppDriverWaitTests writes it out.
    internal static readonly bool CountTime =
        Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_TIME") == "1";

    internal static long _queries;
    internal static long _getTextCalls;
    internal static long _textChars;
    internal static long _waitMs;
    internal static long _waitCount;
    internal static long _terminalWaitMs;
    internal static long _terminalWaitCount;
    internal static long _connectMs;
    internal static long _connectCount;
    internal static long _startMs;
    internal static long _startCount;

    public static string UiaCounters =>
        $"uia-queries={_queries} get-text={_getTextCalls} text-chars={_textChars}";

    public static string TimeCounters =>
        $"start={_startMs}ms/{_startCount} wait={_waitMs}ms/{_waitCount} " +
        $"terminal-wait={_terminalWaitMs}ms/{_terminalWaitCount} connect={_connectMs}ms/{_connectCount} " +
        $"input-delay={_inputDelayMs}ms/{_inputDelayCount}";

    internal static void AddTime(ref long total, ref long count, long elapsed)
    {
        if (CountTime)
        {
            Interlocked.Add(ref total, elapsed);
            Interlocked.Increment(ref count);
        }
    }

    private static void Query()
    {
        if (CountUia)
        {
            _queries++;
        }
    }

    internal static void ReadText(int chars)
    {
        if (CountUia)
        {
            _getTextCalls++;
            _textChars += chars;
        }
    }

    private readonly Process _process;
    private string _exe = string.Empty;
    private string _test = "this test";
    private string[] _reportsBefore = [];
    private readonly string _keyTracePath;
    private bool _closing;

    private AppDriver(Process process, string directory, AutomationElement window, string keyTracePath)
    {
        _process = process;
        Directory_ = directory;
        Window = window;
        _hwnd = new IntPtr(window.Current.NativeWindowHandle);
        _keyTracePath = keyTracePath;
    }

    /// <summary>A driver for another window of the same app (see <see cref="InWindow"/>): its dispose does nothing.</summary>
    private AppDriver(Process process, string directory, IntPtr hwnd, string keyTracePath)
    {
        _process = process;
        Directory_ = directory;
        _hwnd = hwnd;
        Window = AutomationElement.FromHandle(hwnd);
        _keyTracePath = keyTracePath;
        _detached = true;
    }

    /// <summary>False for the driver that owns the process; dispose does nothing for a second window's driver.</summary>
    private readonly bool _detached;

    /// <summary>
    /// The main window's handle, read once: it never changes, and reading it
    /// through UI Automation on every key press and every search blocked while
    /// the app was busy (F3's pages came 250–500 ms apart; the 2026-12-14
    /// slow-test findings, A2).
    /// </summary>
    private readonly IntPtr _hwnd;

    public AutomationElement Window { get; }
    public string Directory_ { get; }
    public string KnownHostsPath => Path.Combine(Directory_, "known_hosts");
    public string SessionsPath => Path.Combine(Directory_, "sessions.json");
    public string SettingsPath => Path.Combine(Directory_, "settings.json");

    /// <summary>The fake Windows app mode / high contrast word the app is pointed at (SSH_WINDOWS_THEME).</summary>
    public string WindowsThemePath => Path.Combine(Directory_, "windows-theme.txt");

    public string ConfigPath => Path.Combine(Directory_, "config");
    public string KeyDirectory => Path.Combine(Directory_, "keys");

    /// <summary>Every key-down the app's UI thread saw; set for every app this driver starts.</summary>
    public string KeyTracePath => _keyTracePath;

    /// <summary>
    /// The trace this app writes for <paramref name="suffix"/> (for example
    /// <c>.clipboard.txt</c>): the key trace's path with that suffix, the same
    /// path <see cref="StartAsync"/> put in the app's environment.
    /// </summary>
    public string TracePath(string suffix) => TracePathFor(_keyTracePath, suffix);

    public int ProcessId => _process.Id;

    /// <summary>
    /// The local ports of this app's own established IPv4 TCP connections to
    /// <paramref name="remotePort"/>, from Windows' TCP table with the owning
    /// process: a connection named by it is this app's, whatever else the
    /// fixture is serving (vetting V12-5).
    /// </summary>
    public int[] LocalPortsTo(int remotePort)
    {
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                uint result = GetExtendedTcpTable(table, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
                if (result == ErrorInsufficientBuffer)
                {
                    continue; // the table grew between the two calls: ask again with the new size
                }

                if (result != 0)
                {
                    throw new Win32Exception((int)result);
                }

                // MIB_TCPTABLE_OWNER_PID: a count, then rows of six DWORDs
                // (state, local address, local port, remote address, remote
                // port, owning pid); ports are in network order in the low word.
                int rows = Marshal.ReadInt32(table);
                var ports = new List<int>();
                for (int row = 0; row < rows; row++)
                {
                    IntPtr at = table + 4 + (row * 24);
                    int state = Marshal.ReadInt32(at);
                    int local = NetworkPort(Marshal.ReadInt32(at + 8));
                    int remote = NetworkPort(Marshal.ReadInt32(at + 16));
                    int owner = Marshal.ReadInt32(at + 20);
                    if (state == MibTcpStateEstablished && remote == remotePort && owner == _process.Id)
                    {
                        ports.Add(local);
                    }
                }

                return [.. ports];
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        throw new InvalidOperationException("the TCP table kept growing while it was read");

        static int NetworkPort(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidAll = 5;
    private const int MibTcpStateEstablished = 5;
    private const uint ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);

    /// <summary>The app window's native handle, for RealInput's foreground check.</summary>
    public IntPtr MainWindowHandle => _hwnd;

    /// <summary>
    /// The main window as UI Automation finds it now. The element captured at
    /// start can go stale after a modal dialog: its tree then answers with
    /// unnamed placeholders and finds nothing, while this same HWND's fresh
    /// element still holds the real content (round two: the drawer button was
    /// there, at the same bounds, while the cached tree had lost it).
    /// </summary>
    private AutomationElement LiveWindow() => AutomationElement.FromHandle(MainWindowHandle);

    /// <summary>
    /// The job every app under test is in. Windows closes this process's handle to it however the process ends, and then ends
    /// what is in the job: a test run that is killed or cancelled leaves no app and no window behind.
    /// </summary>
    private static readonly IntPtr s_job = CreateJob();

    private static IntPtr CreateJob()
    {
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, 144 bytes on x64, all zero but LimitFlags (at 16): JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
        byte[] limits = new byte[144];
        BitConverter.TryWriteBytes(limits.AsSpan(16), 0x2000);
        IntPtr job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero || !SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, limits, limits.Length))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return job;
    }

    private static void EndWithTheTests(Process process)
    {
        // An app that has already ended needs no job; the caller sees its end.
        if (!AssignProcessToJobObject(s_job, process.Handle) && !process.HasExited)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr security, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, byte[] info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    /// <summary>Starts the exe again with the same instance name and app data; returns its exit code.</summary>
    public async Task<int> StartSecondCopyAsync(params string[] args)
    {
        var info = new ProcessStartInfo(_exe) { UseShellExecute = false };
        foreach (string argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        // The first copy's switches, the test's own among them. Its traces stay its own: two writers would lose each other's lines.
        foreach (KeyValuePair<string, string?> pair in _process.StartInfo.Environment)
        {
            info.Environment[pair.Key] = pair.Value;
        }

        foreach (string trace in new[] { "SSH_KEY_TRACE", "SSH_CLIPBOARD_TRACE", "SSH_PRESS_TRACE", "SSH_CREDENTIAL_TRACE" })
        {
            info.Environment.Remove(trace);
        }

        using Process second = Process.Start(info) ?? throw new InvalidOperationException("the second copy did not start");
        FullSpeed.For(second);
        EndWithTheTests(second);
        try
        {
            await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            second.Kill(entireProcessTree: true);
            throw;
        }

        return second.ExitCode;
    }

    /// <summary>
    /// Between the end of an app and the next start: in the second Windows session an app started at once sometimes
    /// stays behind the desktop. Waiting until the desktop is in front is not enough.
    /// </summary>
    private static readonly TimeSpan RestartPause = TimeSpan.FromMilliseconds(20);

    private static long s_lastEnd;

    public static async Task<AppDriver> StartAsync(
        string exe,
        string directory,
        IDictionary<string, string>? env = null,
        bool clipboardNoticed = true,
        string? testName = null,
        IReadOnlyList<string>? args = null)
    {
        testName ??= CurrentTest;
        WaitTrace.Test = testName ?? "?";
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        void Elapsed()
        {
            long elapsed = (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            AddTime(ref _startMs, ref _startCount, elapsed);
            WaitTrace.Add("start", elapsed, WaitTrace.Test);
        }
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (string argument in args ?? [])
        {
            info.ArgumentList.Add(argument);
        }
        info.Environment["SSH_KNOWN_HOSTS"] = Path.Combine(directory, "known_hosts");
        info.Environment["SSH_RDP_KNOWN_HOSTS"] = Path.Combine(directory, "rdp_known_hosts");
        info.Environment["SSH_SESSIONS"] = Path.Combine(directory, "sessions.json");
        info.Environment["SSH_SETTINGS"] = Path.Combine(directory, "settings.json");
        info.Environment["SSH_WINDOW"] = Path.Combine(directory, "window.json");
        // Every app under test sees Windows dark and not in high contrast, whatever
        // this desktop is set to; a test writes another word to the file, before
        // the start or while the app runs.
        string windowsTheme = Path.Combine(directory, "windows-theme.txt");
        if (!File.Exists(windowsTheme))
        {
            File.WriteAllText(windowsTheme, "dark");
        }

        info.Environment["SSH_WINDOWS_THEME"] = windowsTheme;
        // No app under test ever reaches the user's own SSH agent; a test that
        // wants one passes a TestAgent's pipe.
        info.Environment["SSH_AUTH_SOCK"] = $@"\\.\pipe\fkshh-no-agent-{Guid.NewGuid():N}";
        info.Environment["SSH_CONFIG"] = Path.Combine(directory, "config");
        info.Environment["SSH_PUTTY_SESSIONS"] = $@"Software\GlitchPipeTests\NoPutty-{new DirectoryInfo(directory).Name}";
        info.Environment["SSH_PUTTY_HOST_KEYS"] = $@"Software\GlitchPipeTests\NoPuttyKeys-{new DirectoryInfo(directory).Name}";
        info.Environment["SSH_KITTY_SESSIONS"] = $@"Software\GlitchPipeTests\NoKitty-{new DirectoryInfo(directory).Name}";
        info.Environment["SSH_LINK_REGISTRY"] = $@"Software\GlitchPipeTests\NoLinks-{new DirectoryInfo(directory).Name}";
        info.Environment["SSH_WINSCP_SESSIONS"] = Path.Combine(directory, "winscp-none.ini");
        info.Environment["SSH_SECURECRT_CONFIG"] = Path.Combine(directory, "securecrt-none");
        info.Environment["SSH_KEY_DIR"] = Path.Combine(directory, "keys");
        info.Environment["SSH_RECENT"] = Path.Combine(directory, "recent.json");
        info.Environment["SSH_RECENT_SESSIONS"] = Path.Combine(directory, "recent-sessions.json");
        info.Environment["SSH_FAVOURITES"] = Path.Combine(directory, "favourites.json");
        info.Environment["SSH_CREDENTIAL_PREFIX"] = PrefixFor(directory);
        string filesHome = Path.Combine(directory, "files");
        System.IO.Directory.CreateDirectory(filesHome);
        info.Environment["SSH_FILES_HOME"] = filesHome;
        info.Environment["SSH_EDIT_DIR"] = Path.Combine(directory, "edit");
        info.Environment["SSH_VIEW_DIR"] = Path.Combine(directory, "view");
        info.Environment[Ssh.App.SingleInstance.NameVariable] = "test-" + Guid.NewGuid().ToString("N");
        // A chord proves its key reached the app UI thread through this trace;
        // it is a test seam the app already has (MainWindow.TraceKeys). With
        // SSH_KEY_TRACE_DIR the trace outlives the test directory, so a failed
        // gate keeps it. The clipboard, press and credential traces sit beside
        // it, with the same name and a suffix naming what they hold: a failed
        // test can read them after its app is gone.
        string keyTracePath = KeyTracePathFor(directory, testName);
        info.Environment["SSH_KEY_TRACE"] = keyTracePath;
        info.Environment["SSH_CLIPBOARD_TRACE"] = TracePathFor(keyTracePath, ".clipboard.txt");
        info.Environment["SSH_PRESS_TRACE"] = TracePathFor(keyTracePath, ".press.txt");
        info.Environment["SSH_CREDENTIAL_TRACE"] = TracePathFor(keyTracePath, ".credentials.txt");
        // A crash belongs to the test that caused it: without its own folder,
        // the next test's app would show "the last session ended with an error"
        // for a report another test wrote.
        info.Environment["SSH_CRASH_DIR"] = Path.Combine(directory, "crash");
        Directory.CreateDirectory(Path.Combine(directory, "keys"));
        string windowPath = Path.Combine(directory, "window.json");
        if (!File.Exists(windowPath))
        {
            Rect work = SystemParameters.WorkArea;
            var placement = new Ssh.App.WindowPlacement(
                work.Left + Math.Max(0, (work.Width - 1280) / 2),
                work.Top + Math.Max(0, (work.Height - 840) / 2),
                1280,
                840,
                Maximized: false,
                RdpClipboardNoticed: clipboardNoticed);
            File.WriteAllText(windowPath, System.Text.Json.JsonSerializer.Serialize(placement));
        }

        foreach (KeyValuePair<string, string> pair in env ?? new Dictionary<string, string>())
        {
            info.Environment[pair.Key] = pair.Value;
        }

        // A test writes reports itself, and an app before this one may have left one.
        string[] reportsBefore = Reports(info);
        TimeSpan sinceLastEnd = Stopwatch.GetElapsedTime(s_lastEnd);
        if (sinceLastEnd < RestartPause)
        {
            await Task.Delay(RestartPause - sinceLastEnd);
        }

        Process process = Process.Start(info) ?? throw new InvalidOperationException("app did not start");
        FullSpeed.For(process);
        EndWithTheTests(process);
        // The app answers its message queue before the first window is up; that
        // is sooner than a 250 ms poll would notice, and the short first poll
        // then catches the window without adding a quarter second to every test.
        try
        {
            _ = process.WaitForInputIdle(5_000);
        }
        catch (InvalidOperationException)
        {
            // No graphical interface (or already gone): the poll below decides.
        }

        // One wait for the window: the handle appears before the first layout.
        // A tab is not required: with no sessions the app starts on its empty
        // state and the form opens in a dialog.
        var mine = new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id);
        var strip = new PropertyCondition(AutomationElement.AutomationIdProperty, "TabStrip");
        AutomationElement? window = null;
        try
        {
            await WaitAsync(
                () =>
                {
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException($"the app ended before its window was up (exit code {process.ExitCode})");
                    }

                    // The window's own handle first: the handle exists before UI
                    // Automation lists the window under the desktop, so a launch
                    // need not wait for the next 250 ms poll.
                    try
                    {
                        process.Refresh();
                        IntPtr handle = process.MainWindowHandle;
                        if (handle != IntPtr.Zero && WindowNumber(handle) == 1 && AutomationElement.FromHandle(handle) is { } byHandle && IsAppWindow(byHandle, strip))
                        {
                            window = byHandle;
                            return true;
                        }

                        foreach (AutomationElement top in AutomationElement.RootElement.FindAll(TreeScope.Children, mine))
                        {
                            if (IsAppWindow(top, strip) && WindowNumber(new IntPtr(top.Current.NativeWindowHandle)) == 1)
                            {
                                window = top;
                                return true;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is COMException or ElementNotAvailableException)
                    {
                        // A window that is still being built, or one going away,
                        // cannot answer: it is not the app's window yet.
                    }

                    return false;
                },
                TimeSpan.FromSeconds(30),
                "the app's window");
        }
        catch
        {
            // A failed start must not leave the app (and its children) running.
            Elapsed();
            bool ended = process.HasExited;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            KeepCrash(process, ended, reportsBefore, testName ?? "this test");
            process.Dispose();

            // A password this test saved for the app it could not start is not
            // left in the user's Credential Manager (vetting K-13).
            DeleteCredentials(PrefixFor(directory));
            throw;
        }

        var driver = new AppDriver(process, directory, window!, keyTracePath);
        driver._exe = exe;
        driver._test = testName ?? "this test";
        driver._reportsBefore = reportsBefore;

        // The startup screen is ready: a tab, the launcher drawer, the empty
        // state, or the crash notice's question (a popup, so outside the main
        // window's tree). Without this, a test can reach the form before the
        // window's Loaded work has opened it.
        var started = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "TabPill"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "EmptyNewConnection"));
        try
        {
            await WaitAsync(
                () =>
                {
                    // An app that has already ended (the crash seam ends it three
                    // seconds after its window is up) has no first screen to wait for.
                    if (process.HasExited)
                    {
                        return true;
                    }

                    try
                    {
                        return window!.FindFirst(TreeScope.Descendants, started) is not null ||
                            driver.FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, "ConfirmText")) is not null;
                    }
                    catch (Exception ex) when (ex is COMException or ElementNotAvailableException or InvalidOperationException)
                    {
                        // Only a window that is going away with its process may fail
                        // to answer; anything else is a real error.
                        if (process.HasExited)
                        {
                            return true;
                        }

                        if (ex is InvalidOperationException)
                        {
                            throw;
                        }

                        return false;
                    }
                },
                TimeSpan.FromSeconds(15),
                "the first screen");
        }
        catch
        {
            // No first screen: the app (and its children) is killed and the
            // passwords saved for it are deleted, as for a window that never
            // came (vetting K-13).
            Elapsed();
            await driver.DisposeAsync();
            throw;
        }

        Elapsed();
        return driver;
    }

    /// <summary>
    /// True when the element is the app's real window: a window with a handle
    /// and a tab strip. Early in startup UI Automation can list a pane inside
    /// the window (the tab strip's scroller, no window handle of its own) as a
    /// top-level element; only a real window will do.
    /// </summary>
    private static bool IsAppWindow(AutomationElement element, PropertyCondition strip) =>
        element.Current.ControlType == ControlType.Window &&
        element.Current.NativeWindowHandle != 0 &&
        element.FindFirst(TreeScope.Descendants, strip) is not null;

    /// <summary>One of the traces beside the key trace: same path, its own suffix.</summary>
    private static string TracePathFor(string keyTracePath, string suffix) =>
        Path.ChangeExtension(keyTracePath, suffix);

    /// <summary>
    /// The app's key trace: a persistent folder when the gate sets one, else
    /// the test folder. Every launch gets a file of its own, so a test process,
    /// or two in a row, can never count an earlier launch's lines.
    /// </summary>
    private static string KeyTracePathFor(string directory, string? testName)
    {
        string folder = directory;
        string stem = "key-trace";
        if (Environment.GetEnvironmentVariable("SSH_KEY_TRACE_DIR") is { Length: > 0 } traceDir)
        {
            Directory.CreateDirectory(traceDir);
            folder = traceDir;
            stem = string.Concat((testName is { Length: > 0 } ? testName : "app")
                .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        }

        int n = Interlocked.Increment(ref _traceCounter);
        while (Directory.EnumerateFiles(folder, $"{stem}-{n}.*").Any())
        {
            n++;
        }

        return Path.Combine(folder, $"{stem}-{n}.txt");
    }

    // ------------------------------------------------------------------ WPF

    /// <summary>The top-level window the element is in: the main window or the dialog.</summary>
    private IntPtr WindowOf(AutomationElement element)
    {
        Rect bounds = element.Current.BoundingRectangle;
        double x = bounds.Left + (bounds.Width / 2);
        double y = bounds.Top + (bounds.Height / 2);
        foreach (IntPtr top in TopLevelWindows())
        {
            Rect window = AutomationElement.FromHandle(top).Current.BoundingRectangle;
            if (window.Contains(x, y))
            {
                return top;
            }
        }

        return _hwnd;
    }

    public AutomationElement? FindAnywhere(System.Windows.Automation.Condition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        try
        {
            Query();
            if (LiveWindow().FindFirst(TreeScope.Descendants, condition) is { } found)
            {
                return found;
            }

            Query();
            IntPtr[] tops = TopLevelWindows();
            if (tops.Length <= 1)
            {
                return null;
            }

            foreach (IntPtr top in tops)
            {
                if (top == MainWindowHandle)
                {
                    continue;
                }

                Query();
                AutomationElement window = AutomationElement.FromHandle(top);
                if (window.FindFirst(TreeScope.Subtree, condition) is { } other)
                {
                    return other;
                }
            }

            return null;
        }
        catch (InvalidOperationException ex) when (_closing && ex.HResult == CorEInvalidOperation)
        {
            // The app has been asked to close and UI Automation is tearing its
            // windows down: the element is simply not shown any more. Any other
            // invalid operation still fails with its own message.
            return null;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"{ex.Message} (HRESULT 0x{ex.HResult:X8}; exited={_process.HasExited}; closing={_closing})",
                ex);
        }
    }

    private const int CorEInvalidOperation = unchecked((int)0x80131509);

    /// <summary>
    /// The three controls every wait and every connect reads over and over. A
    /// whole-window descendant lookup costs ~35 ms (measured under a locked
    /// desktop); a found element's property read is a fraction of a millisecond.
    /// Only an element that is on screen is reused: a fresh lookup returns the
    /// first *visible* match (the active tab's status line, not a background
    /// tab's), so a cached element that went off screen is dropped and looked up
    /// again. Nothing else is cached: writes and overlays keep a fresh lookup.
    /// </summary>
    private readonly Dictionary<string, AutomationElement> _stable = new(StringComparer.Ordinal);

    private static readonly bool UseStableCache =
        Environment.GetEnvironmentVariable("SSH_NO_STABLE_CACHE") != "1";

    /// <summary>
    /// Elements kept once found: the status and message lines, the form's
    /// Connect, the title bar's buttons and arrows, the file tab's lists,
    /// paths and progress line, and the connection dialog and Settings card
    /// (every form field's guard and every Settings field asks for them). Each whole-window search cost 0.25–0.8 s with
    /// live terminals (the 2026-12-14 slow-test findings, A2). A kept element is
    /// used only while it is on screen and still has its id (the first strip's
    /// ids move to another strip when the groups change).
    /// </summary>
    private static bool IsStable(string automationId) =>
        UseStableCache && (automationId is "StatusLine" or "MessageLine" or "ConnectButton"
            or "NewTabButton" or "TabMenuButton" or "DrawerButton" or "MinimizeButton" or "MaximizeButton"
            or "TabScrollLeft" or "TabScrollRight"
            or "LocalFiles" or "RemoteFiles" or "LocalPath" or "RemotePath" or "FilesProgress"
            or "ConnectDialog" or "SettingsCard");

    public AutomationElement? Find(string automationId)
    {
        if (IsStable(automationId) && _stable.TryGetValue(automationId, out AutomationElement? cached))
        {
            try
            {
                if (!cached.Current.IsOffscreen && cached.Current.AutomationId == automationId)
                {
                    return cached;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Destroyed with its tab or form; look it up again.
            }
            catch (InvalidOperationException)
            {
                // The tree is being rebuilt (a closing app); look it up again.
            }

            _stable.Remove(automationId);
        }

        AutomationElement? found =
            FindAnywhere(new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        if (found is not null && IsStable(automationId))
        {
            _stable[automationId] = found;
        }

        return found;
    }

    public AutomationElement Get(string automationId)
    {
        GuardFormElement(automationId);

        // A Settings field already on screen needs no page switch: two fewer
        // whole-window searches per field (the 2026-12-14 slow-test findings, A3).
        if (SettingsPageOf(automationId) is not null && Find(automationId) is { } shown && !shown.Current.IsOffscreen)
        {
            return shown;
        }

        ShowSettingsPage(automationId);
        return Find(automationId) ?? throw new InvalidOperationException(
            $"{automationId} not found (exited={_process.HasExited}{(HasExited ? $", code={ExitCode}" : string.Empty)}, closing={_closing})");
    }

    /// <summary>Each settings element's page in the category list (PLAN.md 5).</summary>
    private static readonly Dictionary<string, string> SettingsElementPages = new(StringComparer.Ordinal)
    {
        ["InterfaceFontCombo"] = "SettingsPageAppearance",
        ["TerminalFontCombo"] = "SettingsPageAppearance",
        ["TerminalFontSizeField"] = "SettingsPageAppearance",
        ["TabTitleCombo"] = "SettingsPageAppearance",
        ["DrawerPlacementCombo"] = "SettingsPageAppearance",
        ["ThemeCombo"] = "SettingsPageAppearance",
        ["ThemeNote"] = "SettingsPageAppearance",
        ["ColorSchemeCombo"] = "SettingsPageAppearance",
        ["WindowColoursCombo"] = "SettingsPageAppearance",
        ["ColorSchemeSwatches"] = "SettingsPageAppearance",
        ["TabFontCombo"] = "SettingsPageAppearance",
        ["TabFontWidthCombo"] = "SettingsPageAppearance",
        ["CursorShapeCombo"] = "SettingsPageAppearance",
        ["CursorBlinkCheck"] = "SettingsPageAppearance",
        ["WordDelimitersField"] = "SettingsPageTerminal",
        ["DefaultDelimitersButton"] = "SettingsPageTerminal",
        ["ClickDriftField"] = "SettingsPageTerminal",
        ["RightClickPastesCheck"] = "SettingsPageTerminal",
        ["EditMultiLinePasteCheck"] = "SettingsPageTerminal",
        ["ServerSetsClipboardCheck"] = "SettingsPageTerminal",
        ["LogTimestampsCheck"] = "SettingsPageTerminal",
        ["ScrollbackLinesField"] = "SettingsPageTerminal",
        ["ScrollToBottomOnInputCheck"] = "SettingsPageTerminal",
        ["BellCombo"] = "SettingsPageTerminal",
        ["BellToneField"] = "SettingsPageTerminal",
        ["BellToneHint"] = "SettingsPageTerminal",
        ["BellLengthField"] = "SettingsPageTerminal",
        ["PlayBellToneButton"] = "SettingsPageTerminal",
        ["LogFolderField"] = "SettingsPageTerminal",
        ["LogKeepDaysField"] = "SettingsPageTerminal",
        ["HighlightCheck"] = "SettingsPageTerminal",
        ["HighlightRedField"] = "SettingsPageTerminal",
        ["HighlightYellowField"] = "SettingsPageTerminal",
        ["HighlightGreenField"] = "SettingsPageTerminal",
        ["HighlightCyanField"] = "SettingsPageTerminal",
        ["HighlightPreview"] = "SettingsPageTerminal",
        ["KeepAliveDefaultField"] = "SettingsPageConnections",
        ["CompressionDefaultCombo"] = "SettingsPageConnections",
        ["WakeProgramField"] = "SettingsPageConnections",
        ["BrowseWakeProgramButton"] = "SettingsPageConnections",
        ["ReconnectCheck"] = "SettingsPageConnections",
        ["AgentForwardingCheck"] = "SettingsPageConnections",
        ["AskBeforeAgentSignsCheck"] = "SettingsPageConnections",
        ["AgentKeysMessage"] = "SettingsPageConnections",
        ["AgentKeyType"] = "SettingsPageConnections",
        ["AgentKeyComment"] = "SettingsPageConnections",
        ["AgentKeyField"] = "SettingsPageConnections",
        ["AgentKeyAddButton"] = "SettingsPageConnections",
        ["AgentKeyPassphrase"] = "SettingsPageConnections",
        ["EditorField"] = "SettingsPageFiles",
        ["BrowseEditorButton"] = "SettingsPageFiles",
        ["ViewerField"] = "SettingsPageFiles",
        ["BrowseViewerButton"] = "SettingsPageFiles",
        ["StartupList"] = "SettingsPageStartup",
        ["StartupEmpty"] = "SettingsPageStartup",
        ["StartupUpButton"] = "SettingsPageStartup",
        ["StartupDownButton"] = "SettingsPageStartup",
        ["StartupActiveButton"] = "SettingsPageStartup",
        ["StartupRemoveButton"] = "SettingsPageStartup",
        ["StartupAddCombo"] = "SettingsPageStartup",
        ["StartupAddButton"] = "SettingsPageStartup",
        ["CheckUpdatesCheck"] = "SettingsPageStartup",
        ["KeysPutBackButton"] = "SettingsPageKeyboard",
        ["KeyboardScroll"] = "SettingsPageKeyboard",
    };

    /// <summary>A settings element's page; a key row's field, mark and ↺ are on Keyboard.</summary>
    private static string? SettingsPageOf(string automationId) =>
        SettingsElementPages.TryGetValue(automationId, out string? page) ? page
        : automationId.StartsWith("Key_", StringComparison.Ordinal) ||
            automationId.StartsWith("KeyReset_", StringComparison.Ordinal) ||
            automationId.StartsWith("KeyChanged_", StringComparison.Ordinal) ? "SettingsPageKeyboard"
        : null;

    /// <summary>
    /// A settings field's page: while the settings card shows and the field is
    /// on another page, select that page as a user clicking its category does,
    /// and wait for the field to show. Nothing happens outside Settings.
    /// </summary>
    private void ShowSettingsPage(string automationId)
    {
        if (SettingsPageOf(automationId) is not { } page ||
            Find("SettingsCard") is null ||
            Find(page) is not { } item ||
            ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected)
        {
            return;
        }

        Invoke(page);
        WaitAsync(
            () => Find(automationId) is { } shown && !shown.Current.IsOffscreen,
            TimeSpan.FromSeconds(5),
            $"{automationId}'s page").GetAwaiter().GetResult();
    }

    public string Text(string automationId) => Find(automationId)?.Current.Name ?? string.Empty;

    /// <summary>A list's item names, in order (the Startup page's list).</summary>
    public string[] ListItems(string automationId) =>
    [
        .. Get(automationId)
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name),
    ];

    /// <summary>Waits until <paramref name="automationId"/> has the keyboard focus, so typing goes there.</summary>
    public Task WaitFocusAsync(string automationId, string what) =>
        WaitAsync(() => Find(automationId)?.Current.HasKeyboardFocus == true, TimeSpan.FromSeconds(5), what);

    public void SetValue(string automationId, string value)
    {
        GuardFormElement(automationId);
        ((ValuePattern)Get(automationId).GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);
    }

    public string Value(string automationId) =>
        ((ValuePattern)Get(automationId).GetCurrentPattern(ValuePattern.Pattern)).Current.Value;

    public string ComboSelection(string automationId)
    {
        AutomationElement combo = Get(automationId);
        if (!combo.TryGetCurrentPattern(SelectionPattern.Pattern, out object? pattern))
        {
            return string.Empty;
        }

        AutomationElement[] selected = ((SelectionPattern)pattern).Current.GetSelection();
        return selected.Length > 0 ? selected[0].Current.Name : string.Empty;
    }

    public void Invoke(string automationId)
    {
        GuardFormElement(automationId);
        var element = Get(automationId);
        if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out object? pattern) &&
            element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? select))
        {
            // A list item has no InvokePattern; the user's click on it selects it
            // (the settings category list).
            ((SelectionItemPattern)select).Select();
            return;
        }

        try
        {
            ((InvokePattern)pattern!).Invoke();
        }
        catch (ElementNotEnabledException ex)
        {
            throw new InvalidOperationException(
                $"{automationId} is not enabled (dialog={Find("ConnectDialog") is not null}, main enabled={Window.Current.IsEnabled})", ex);
        }
    }

    public bool IsShown(string automationId) => Find(automationId) is { } element && !element.Current.IsOffscreen;

    /// <summary>
    /// The main window's answer to the system's hit test (WM_NCHITTEST) at a
    /// screen point in device pixels: what a real pointer there would grab
    /// (17 is HTBOTTOMRIGHT, 1 HTCLIENT). It moves nothing.
    /// </summary>
    public int HitTest(double x, double y)
    {
        var hwnd = _hwnd;
        nint point = (nint)(((int)Math.Round(y) << 16) | ((int)Math.Round(x) & 0xFFFF));
        _ = SendMessageTimeout(hwnd, WmNcHitTest, 0, point, SmtoBlock | SmtoAbortIfHung, 5_000, out nint result);
        return (int)result;
    }

    private const uint WmNcHitTest = 0x0084;

    public string AllText() => string.Join('\n', Window
        .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
        .Cast<AutomationElement>()
        .Select(element => element.Current.Name));

    public AutomationElement? FindButton(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    public void SelectCombo(string automationId, string name)
    {
        AutomationElement combo = Get(automationId);
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement item = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
            ?? throw new InvalidOperationException($"{automationId} item {name} not found");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    public string[] ComboItems(string automationId)
    {
        AutomationElement combo = Get(automationId);
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        string[] items = combo.FindAll(TreeScope.Descendants, new PropertyCondition(
                AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>()
            .Select(item => item.Current.Name)
            .ToArray();
        expand.Collapse();
        return items;
    }

    public AutomationElement? FindDataItem(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    public AutomationElement? FindCheckBox(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    public ToggleState CheckBoxState(string name)
    {
        AutomationElement check = FindCheckBox(name)
            ?? throw new InvalidOperationException($"checkbox {name} not found");
        return ((TogglePattern)check.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
    }

    /// <summary>
    /// The pills' × buttons on screen (only the active tab's pill shows one, PLAN.md 7), searched in the strips, where the pills
    /// are, not in the whole window with its terminals (seconds a search; the
    /// 2026-12-14 slow-test findings, B).
    /// </summary>
    public AutomationElement[] CloseTabButtons() =>
    [
        .. Strips().SelectMany(strip => strip.FindAll(TreeScope.Descendants, CloseButtonCondition).Cast<AutomationElement>())
            .Where(button => !button.Current.IsOffscreen),
    ];

    /// <summary>
    /// The ids of the elements on screen inside <paramref name="containerId"/>,
    /// read in one UI Automation call: for checks that many fields are or are
    /// not shown, where an <see cref="IsShown"/> of an absent id searches the
    /// whole window and its popups each time.
    /// </summary>
    public HashSet<string> ShownIdsIn(string containerId)
    {
        AutomationElement container = Get(containerId);
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        using (cache.Activate())
        {
            return
            [
                .. container.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition)
                    .Cast<AutomationElement>()
                    .Where(element => !(bool)element.GetCachedPropertyValue(AutomationElement.IsOffscreenProperty))
                    .Select(element => (string)element.GetCachedPropertyValue(AutomationElement.AutomationIdProperty))
                    .Where(id => id.Length > 0),
            ];
        }
    }

    private static readonly PropertyCondition CloseButtonCondition =
        new(AutomationElement.AutomationIdProperty, "TabCloseButton");

    /// <summary>
    /// Closes a pill's tab as a user does: the active tab by its ×; any other
    /// by its pill menu's Close Tab, which closes it without switching to it
    /// (only the active pill shows a ×, PLAN.md 7).
    /// </summary>
    public async Task ClosePillAsync(Index index)
    {
        AutomationElement pill = Pills()[index];
        if (pill.FindFirst(TreeScope.Descendants, CloseButtonCondition) is { } close && !close.Current.IsOffscreen)
        {
            Click(close);
            return;
        }

        await OpenContextMenuAsync(pill);
        Click(await WaitMenuItemAsync("Close Tab", TimeSpan.FromSeconds(5)));
    }

    public async Task OpenContextMenuAsync(AutomationElement element)
    {
        // The Menu key goes to whichever window has the keyboard, so the
        // element must really have it first. A fixed pause was not enough
        // under load, and with an RDP tab connected the key then went to
        // another window and no menu opened (gate runs 375 and 407).
        var watch = Stopwatch.StartNew();
        while (true)
        {
            element.SetFocus();
            await Task.Delay(50);
            _contextMenuFocus = string.Empty;
            bool focused;
            try
            {
                focused = element.Current.HasKeyboardFocus ||
                    element.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.HasKeyboardFocusProperty, true)) is not null;
            }
            catch (ElementNotAvailableException)
            {
                focused = false;
            }

            if (focused)
            {
                break;
            }

            if (watch.Elapsed > TimeSpan.FromSeconds(1))
            {
                // Some elements never report the keyboard although the key
                // reaches them: press as before, and keep where the keyboard
                // was for the menu wait's message if no menu opens.
                IntPtr at = FocusedHwnd();
                string className;
                try
                {
                    className = at == IntPtr.Zero ? "none" : AutomationElement.FromHandle(at).Current.ClassName;
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
                {
                    className = "gone";
                }

                _contextMenuFocus = $"; the element had not taken the keyboard after 1 s, which was in 0x{at.ToInt64():X} ({className})";
                break;
            }
        }

        await KeyAsync(0x5D); // VK_APPS
    }

    private string _contextMenuFocus = string.Empty;

    /// <summary>A menu item that has a submenu opens it; one without a submenu is invoked.</summary>
    private static void Expand(AutomationElement item)
    {
        if (item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? expand))
        {
            ((ExpandCollapsePattern)expand).Expand();
            return;
        }

        Click(item);
    }

    /// <summary>
    /// A menu item of the open menu <paramref name="menu"/>, or null as soon as
    /// that menu has closed: a wait that ran out its whole timeout on a menu a
    /// reconnect had closed cost 3.3 s (the 2026-12-14 slow-test findings, B).
    /// </summary>
    public async Task<AutomationElement?> WaitMenuItemOrCloseAsync(IntPtr menu, string name, TimeSpan timeout)
    {
        AutomationElement window = AutomationElement.FromHandle(menu);
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.NameProperty, name));
        AutomationElement? item = null;
        try
        {
            await WaitAsync(
                () => !TopLevelWindows().Contains(menu) || (item = window.FindFirst(TreeScope.Descendants, condition)) is not null,
                timeout,
                $"menu item {name} or its menu closed");
        }
        catch (Exception ex) when (ex is TimeoutException or ElementNotAvailableException)
        {
            return null;
        }

        return item;
    }

    /// <summary>The tab menu's items that live one submenu deep, and that submenu's name.</summary>
    private static readonly Dictionary<string, string> TabSubmenuOf = new(StringComparer.Ordinal)
    {
        ["Log to File"] = "Terminal",
        ["Reset Screen and Scrollback"] = "Terminal",
        ["Send Input to All Tabs"] = "All Tabs",
        ["Leave This Tab Out"] = "All Tabs",
        ["Reconnect All"] = "All Tabs",
        ["Join All Tabs"] = "All Tabs",
        ["Arrange Tabs…"] = "All Tabs",
        ["Save Layout…"] = "Layouts",
    };

    public async Task<AutomationElement> WaitMenuItemAsync(string name, TimeSpan timeout)
    {
        // An item in one of the tab menu's submenus: open that submenu first.
        if (TabSubmenuOf.TryGetValue(name, out string? submenu))
        {
            AutomationElement parent = await WaitMenuItemAsync(submenu, timeout);
            if (parent.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object pattern) &&
                ((ExpandCollapsePattern)pattern).Current.ExpandCollapseState != ExpandCollapseState.Expanded)
            {
                ((ExpandCollapsePattern)pattern).Expand();
            }
        }

        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, Window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.NameProperty, name));
        AutomationElement? item = null;
        await WaitAsync(() => (item = AutomationElement.RootElement.FindFirst(TreeScope.Descendants, condition)) is not null, timeout, $"menu item {name}{_contextMenuFocus}");
        return item!;
    }

    /// <summary>
    /// How many pills the strips hold now: one look, no asking again. For a
    /// window that may have none (the empty state, a dialog before Connect):
    /// <see cref="Pills"/> takes an empty answer for a strip being rebuilt and
    /// asks again for 2 s, 3.3–9 s in all with the window's searches (the
    /// 2026-12-14 slow-test findings, A1). Inside a wait it is polled anyway.
    /// </summary>
    public int PillCount() => Strips().Sum(strip => PillsIn(strip).Length);

    /// <summary>The tab pills. A window with tabs always has a pill, so an
    /// empty answer means the tree was being rebuilt: ask again. Where there
    /// may be no tab at all, <see cref="PillCount"/>. The search is scoped to the
    /// tab strip, whose element never changes: a whole-window FindAll costs
    /// ~35 ms (measured under a locked desktop) against ~2 ms in the strip, and
    /// waits ask for the pills over and over.</summary>
    public AutomationElement[] Pills()
    {
        for (int attempt = 0; ; attempt++)
        {
            List<AutomationElement> all = [];
            foreach (AutomationElement strip in Strips())
            {
                all.AddRange(PillsIn(strip));
            }

            if (all.Count > 0 || attempt == 40)
            {
                return [.. all];
            }

            _tabStrip = null; // no pills: the kept strip may be one that went

            Thread.Sleep(50);
        }
    }

    /// <summary>Every group's strip, group 1 first, then reading order.</summary>
    private AutomationElement[] Strips()
    {
        List<AutomationElement> strips = [];
        if (FirstStrip() is { } titleRow)
        {
            strips.Add(titleRow);
        }

        strips.AddRange(GroupStrips());
        return [.. strips];
    }

    /// <summary>
    /// The first group's strip, kept: a whole-window search costs ~35 ms
    /// (measured under a locked desktop) and waits ask for the pills over and
    /// over. A strip that went (Join, a new first group) or that is now another
    /// group's (a split on group 1's left) is looked up again.
    /// </summary>
    private AutomationElement? FirstStrip()
    {
        if (_tabStrip is { } kept)
        {
            try
            {
                // A strip taken out of the window (its group gone: Join, the last
                // tab closed) can still answer, offscreen.
                if (kept.Current.AutomationId == "TabStrip" && !kept.Current.IsOffscreen)
                {
                    return kept;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Gone with its group; look it up again.
            }

            _tabStrip = null;
        }

        try
        {
            return _tabStrip = Find("TabStrip");
        }
        catch (InvalidOperationException)
        {
            return null; // the window is between layouts; the caller asks again
        }
    }

    private AutomationElement? _tabStrip;

    /// <summary>Every strip on screen, the first group's strip first.</summary>
    public AutomationElement[] AllStrips() => Strips();

    /// <summary>
    /// Every group strip after the first, in reading order. The strips sit in
    /// panels that have no automation element, so they are the window's own
    /// children: one level, not the whole tree.
    /// </summary>
    private AutomationElement[] GroupStrips() =>
    [
        .. Window.FindAll(TreeScope.Children, GroupStripCondition)
            .Cast<AutomationElement>()
            .OrderBy(strip => GroupNumberOf(strip))
    ];

    private static readonly PropertyCondition GroupStripCondition =
        new(AutomationElement.AutomationIdProperty, "GroupTabStrip");

    private static int GroupNumberOf(AutomationElement strip)
    {
        // The name is "group <n> tabs", n counting from 2 in reading order.
        string name = strip.Current.Name;
        int at = name.IndexOf(' ', StringComparison.Ordinal) + 1;
        int end = name.IndexOf(' ', at);
        return at > 0 && end > at && int.TryParse(name[at..end], out int number) ? number : int.MaxValue;
    }

    private static AutomationElement[] PillsIn(AutomationElement strip)
    {
        try
        {
            return [.. strip.FindAll(TreeScope.Descendants, TabPillCondition).Cast<AutomationElement>()];
        }
        catch (ElementNotAvailableException)
        {
            return [];
        }
    }

    /// <summary>One group's pills (0 is group 1, the title bar's strip).</summary>
    public AutomationElement[] GroupPills(int group)
    {
        if (group == 0)
        {
            return FirstStrip() is { } first ? PillsIn(first) : [];
        }

        AutomationElement[] strips = GroupStrips();
        return group > strips.Length ? [] : PillsIn(strips[group - 1]);
    }

    /// <summary>Every visible terminal surface: one per group's front tab.</summary>
    public AutomationElement[] ShownTerminals() =>
    [
        .. LiveWindow()
            .FindAll(TreeScope.Descendants, TerminalCondition)
            .Cast<AutomationElement>()
            .Where(terminal => !terminal.Current.IsOffscreen),
    ];

    /// <summary>Every visible tab's surface (the group's content rectangle), in reading order.</summary>
    public AutomationElement[] ShownTabSurfaces() =>
    [
        .. LiveWindow()
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabSurface"))
            .Cast<AutomationElement>()
            .Where(surface => !surface.Current.IsOffscreen && surface.Current.BoundingRectangle.Width > 0)
            .OrderBy(surface => surface.Current.BoundingRectangle.Left),
    ];

    private static readonly PropertyCondition TabPillCondition =
        new(AutomationElement.AutomationIdProperty, "TabPill");

    /// <summary>Title and badge words inside a tab pill, e.g. "sshtest@127.0.0.1 closed".</summary>
    public static string PillText(AutomationElement pill) => string.Join(        ' ',
        pill.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(e => e.Current.Name)
            .Where(n => n.Length > 0));

    /// <summary>The pills' accessible names, in strip order.</summary>
    public string[] PillNames() => [.. Pills().Select(pill => pill.Current.Name)];

    /// <summary>The title a pill shows, from its <c>TabTitleText</c>.</summary>
    public string PillTitle(int index)
    {
        AutomationElement title = Pills()[index].FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "TabTitleText"))
            ?? throw new InvalidOperationException($"pill {index} has no title");
        return title.Current.Name;
    }

    /// <summary>
    /// The text of a file the app may be appending to; empty when there is none yet.
    /// Read without a lock: with one, a line the app writes right then is lost.
    /// </summary>
    public static string ReadShared(string path)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private const int SharingViolation = unchecked((int)0x80070020);

    // Shared by the waits here and Term.WaitForAsync.
    internal static readonly int[] WaitDelays = [15, 25, 40, 60, 100, 150, 250];

    private static readonly object WaitMatched = new();

    public static async Task WaitAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        await WaitLoopAsync(() => condition() ? WaitMatched : null, timeout, what);
    }

    public static async Task<T> WaitAsync<T>(Func<T?> probe, TimeSpan timeout, string what) where T : class
    {
        return await WaitLoopAsync(probe, timeout, what);
    }

    private static async Task<T> WaitLoopAsync<T>(Func<T?> probe, TimeSpan timeout, string what) where T : class
    {
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        bool timedOut = false;
        try
        {
            var watch = Stopwatch.StartNew();
            int poll = 0;
            while (watch.Elapsed < timeout)
            {
                try
                {
                    if (probe() is { } found)
                    {
                        return found;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // The tree changed under us; ask again.
                }
                catch (IOException ex) when (ex.HResult == SharingViolation)
                {
                    // The app is saving the file the condition reads; ask again.
                }

                await Task.Delay(WaitDelays[Math.Min(poll++, WaitDelays.Length - 1)]);
            }

            throw new TimeoutException($"timed out after {timeout.TotalSeconds:0} s waiting for {what}");
        }
        catch (TimeoutException)
        {
            timedOut = true;
            throw;
        }
        finally
        {
            if (CountTime || WaitTrace.Path is not null)
            {
                long elapsed = (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                AddTime(ref _waitMs, ref _waitCount, elapsed);
                WaitTrace.Add("wait", elapsed, what, timedOut);
            }
        }
    }

    public void Close()
    {
        _closing = true;
        ((WindowPattern)Window.GetCurrentPattern(WindowPattern.Pattern)).Close();
    }

    /// <summary>
    /// Posts WM_CLOSE to the main window. <see cref="Close"/>'s WindowPattern
    /// is refused while a modal dialog disables the window.
    /// </summary>
    public void PostClose() => _ = PostMessage(_hwnd, 0x0010, 0, 0);

    /// <summary>Where the keyboard is and where the last posted key went, for an Escape diagnosis.</summary>
    public string FocusDiagnosis()
    {
        string id = "(none)";
        string elementWindow = "(none)";
        try
        {
            AutomationElement? element = AutomationElement.FocusedElement;
            if (element is not null)
            {
                id = element.Current.AutomationId;
                IntPtr hwnd = new(element.Current.NativeWindowHandle);
                elementWindow = hwnd == IntPtr.Zero ? "(none)" : $"0x{hwnd:X}";
            }
        }
        catch (ElementNotAvailableException)
        {
            id = "(gone)";
        }

        return $"focused=0x{FocusedHwnd():X} element={id} elementWindow={elementWindow} posted=0x{LastPostedWindow:X}";
    }

    /// <summary>Ends the active tab's session the way a user does: `exit` in the shell, then the ended tab's links.</summary>
    public async Task ExitAsync()
    {
        Term term = await ActiveTerminalAsync();
        await term.RunAsync("exit");
        await WaitAsync(() => IsShown("StatusReconnect"), TimeSpan.FromSeconds(10), "the ended tab's Reconnect");
    }

    /// <summary>
    /// How many SSH connections this app made to <paramref name="port"/>, from
    /// its own key trace's <c>ssh-connect</c> lines (the line is written before
    /// each connect, so failed attempts count too). The port is the whole text
    /// after the last <c>:</c>, so 222 does not match 2222. A trace that is
    /// missing or being written returns 0.
    /// </summary>
    public int SshConnects(int port)
    {
        string text;
        try
        {
            if (!File.Exists(KeyTracePath))
            {
                return 0;
            }

            using var stream = new FileStream(KeyTracePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (IOException)
        {
            return 0;
        }

        string wanted = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        int count = 0;
        foreach (string line in text.Split('\n'))
        {
            int at = line.IndexOf(" ssh-connect ", StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            string tail = line[(at + " ssh-connect ".Length)..].TrimEnd('\r');
            int colon = tail.LastIndexOf(':');
            if (colon >= 0 && string.Equals(tail[(colon + 1)..], wanted, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;

    // ----------------------------------------------------------- terminal

    private static readonly PropertyCondition TerminalCondition = new(AutomationElement.ClassNameProperty, "WPFTermControl");

    private static readonly PropertyCondition TerminalCardCondition = new(AutomationElement.AutomationIdProperty, "TerminalCard");

    /// <summary>The terminal inside the file tab's command line.</summary>
    public async Task<Term> FilesTerminalAsync()
    {
        AutomationElement? terminal = null;
        await WaitAsync(
            () =>
            {
                try
                {
                    Rect console = Get("FilesConsole").Current.BoundingRectangle;
                    terminal = LiveWindow().FindAll(TreeScope.Descendants, TerminalCondition)
                        .Cast<AutomationElement>()
                        .FirstOrDefault(element =>
                        {
                            Rect rect = element.Current.BoundingRectangle;
                            return rect.Width > 0 &&
                                console.Contains(new Point(rect.Left + (rect.Width / 2), rect.Top + (rect.Height / 2)));
                        });
                    return terminal is not null;
                }
                catch (COMException)
                {
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(15),
            "the file tab's terminal");
        return Term.For(terminal!);
    }

    /// <summary>The active terminal right now, or null; it does not wait.</summary>
    private Term? FindActiveTerminal()
    {
        try
        {
            Query();
            // The OS focus is the truth after a tab switch: the native
            // terminal window may not be in the window's UIA tree yet.
            IntPtr focusedHwnd = FocusedHwnd();
            if (focusedHwnd != IntPtr.Zero)
            {
                AutomationElement direct = AutomationElement.FromHandle(focusedHwnd);
                if (direct.Current.ClassName == "WPFTermControl")
                {
                    return Term.For(direct);
                }
            }

            AutomationElement[] all =
            [
                .. LiveWindow().FindAll(TreeScope.Descendants, new OrCondition(TerminalCondition, TerminalCardCondition)).Cast<AutomationElement>()
            ];
            AutomationElement[] terminals =
                [.. all.Where(element => element.Current.ClassName == "WPFTermControl")];
            AutomationElement[] cards =
                [.. all.Where(element => element.Current.AutomationId == "TerminalCard")];

            // The connection puts the keyboard in the visible terminal;
            // a hidden tab's native window can still report on-screen.
            AutomationElement? focused = terminals.FirstOrDefault(
                element => element.Current.HasKeyboardFocus && element.Current.NativeWindowHandle != 0);
            if (focused is not null)
            {
                return Term.For(focused);
            }

            foreach (AutomationElement card in cards)
            {
                System.Windows.Rect bounds = card.Current.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                {
                    continue;
                }

                AutomationElement? terminal = terminals.FirstOrDefault(element =>
                    element.Current.NativeWindowHandle != 0 &&
                    !element.Current.IsOffscreen &&
                    bounds.IntersectsWith(element.Current.BoundingRectangle));
                if (terminal is not null)
                {
                    return Term.For(terminal);
                }
            }

            foreach (AutomationElement element in terminals)
            {
                if (!element.Current.IsOffscreen && element.Current.NativeWindowHandle != 0)
                {
                    return Term.For(element);
                }
            }

            return null;
        }
        catch (ElementNotAvailableException)
        {
            // The tree changed under us; ask again.
            return null;
        }
    }

    /// <summary>
    /// The active terminal once it is no longer <paramref name="previous"/>: a
    /// tab switch can be reported before its native terminal has the focus, so
    /// a read straight after a pill click can still be the old tab. The
    /// arrival wait is 15 s; a desktop that never switches (a stuck app) fails
    /// loudly.
    /// </summary>
    public Task<Term> ActiveTerminalAfterAsync(IntPtr previous) =>
        WaitAsync(
            () =>
            {
                Term? terminal = FindActiveTerminal();
                return terminal is not null && terminal.Hwnd != previous ? terminal : null;
            },
            TimeSpan.FromSeconds(15),
            $"the active terminal to change from 0x{previous:X}");

    public Task<Term> ActiveTerminalAsync() =>
        WaitAsync(FindActiveTerminal, TimeSpan.FromSeconds(15), "a visible terminal");

    /// <summary>Working set (or private bytes) of the app, in MB. One process: no browser.</summary>
    public double WorkingSetMb(bool privateBytes = false)
    {
        _process.Refresh();
        return (privateBytes ? _process.PrivateMemorySize64 : _process.WorkingSet64) / (1024.0 * 1024.0);
    }

    /// <summary>
    /// Ends the Windows session the way logoff does: WM_QUERYENDSESSION and
    /// WM_ENDSESSION to every top-level window of the app's process (B-1), then
    /// waits for the process to exit. Sent messages only; the locked desktop
    /// needs it.
    /// </summary>
    public async Task EndWindowsSessionAsync()
    {
        const uint wmQueryEndSession = 0x0011;
        const uint wmEndSession = 0x0016;
        nint logoff = unchecked((nint)0x80000000); // ENDSESSION_LOGOFF
        _ = EnumWindows(
            (hwnd, unused) =>
            {
                _ = unused;
                _ = GetWindowThreadProcessId(hwnd, out uint process);
                if (process == _process.Id)
                {
                    _ = SendMessageTimeout(hwnd, wmQueryEndSession, 0, logoff, SmtoBlock | SmtoAbortIfHung, 5_000, out _);
                    _ = SendMessageTimeout(hwnd, wmEndSession, (nint)1, logoff, SmtoBlock | SmtoAbortIfHung, 5_000, out _);
                }

                return true;
            },
            IntPtr.Zero);

        try
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            Assert.Fail("the app did not exit at logoff");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_detached)
        {
            return;
        }

        long began = Stopwatch.GetTimestamp();
        try
        {
            bool ended = _process.HasExited;
            if (!ended)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();

                // The next start would say that this one ended without closing.
                string crash = _process.StartInfo.Environment["SSH_CRASH_DIR"] ?? Path.Combine(Directory_, "crash");
                foreach (string mark in Directory.Exists(crash) ? Directory.GetFiles(crash, "running-*.txt") : [])
                {
                    File.Delete(mark);
                }
            }

            s_lastEnd = Stopwatch.GetTimestamp();
            KeepCrash(_process, ended, _reportsBefore, _test);
            _process.Dispose();
            DeleteCredentials(CredentialPrefix);
        }
        finally
        {
            // The close is part of a test's time too; the name is cleared after
            // it, so a wait before the next test's launch is not named after
            // this one.
            WaitTrace.Add("dispose", (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds, WaitTrace.Test);
            WaitTrace.Test = "?";
        }
    }

    /// <summary>The running test (<see cref="TestSetup"/>), for the traces and crash reports of an app started without a name.</summary>
    internal static string? CurrentTest { get; set; }

    /// <summary>What the apps of this test left at their end: a crash, or the report of a fault that ended nothing.</summary>
    private static readonly ConcurrentQueue<(bool Crash, string Text)> s_left = new();

    /// <summary>The crash and fault reports in the folder an app writes them to (CrashReport).</summary>
    private static string[] Reports(ProcessStartInfo info) =>
        info.Environment["SSH_CRASH_DIR"] is { } folder && Directory.Exists(folder)
            ? [.. Directory.GetFiles(folder, "crash-*.txt"), .. Directory.GetFiles(folder, "fault-*.txt")]
            : [];

    /// <summary>
    /// Reads, while the test's folder is still there, what tells of a crash: a report that was not there before the start, or the
    /// exit code of an app that ended by itself (0 is the only right one). To a test an app that crashed as it closed has closed.
    /// An app started with SSH_TEST_CRASH is meant to crash.
    /// </summary>
    private static void KeepCrash(Process process, bool ended, string[] reportsBefore, string test)
    {
        if (process.StartInfo.Environment.TryGetValue("SSH_TEST_CRASH", out string? meant) && meant is { Length: > 0 })
        {
            return;
        }

        string app = $"the app of {test} ({(ended ? $"exit code {process.ExitCode}" : "ended by the test")})";
        bool told = false;
        foreach (string report in Reports(process.StartInfo).Except(reportsBefore))
        {
            bool crash = Path.GetFileName(report).StartsWith("crash-", StringComparison.Ordinal);
            told |= crash;
            s_left.Enqueue((crash, $"{app} left {Path.GetFileName(report)}:\n{ReadShared(report)}"));
        }

        if (ended && process.ExitCode != 0 && !told)
        {
            s_left.Enqueue((true, $"{app} left no crash report"));
        }
    }

    /// <summary>After each test (<see cref="TestSetup"/>): prints the faults, and fails the test when one of its apps crashed.</summary>
    public static void FailOnCrash(TestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var crashes = new List<string>();
        while (s_left.TryDequeue(out (bool Crash, string Text) left))
        {
            if (left.Crash)
            {
                crashes.Add(left.Text);
            }
            else
            {
                context.WriteLine(left.Text);
            }
        }

        if (crashes.Count > 0)
        {
            throw new AssertFailedException(string.Join('\n', crashes));
        }
    }

    /// <summary>
    /// A test's fixed pause, traced: one <c>pause</c> line with this statement's
    /// file and line, so a nightly can say how much of a test's time is the
    /// pauses it makes. The pause itself is unchanged, and a trace that cannot
    /// be written never fails the test.
    /// </summary>
    public static async Task PauseAsync(int milliseconds, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        long began = Stopwatch.GetTimestamp();
        await Task.Delay(milliseconds);
        WaitTrace.Add("pause", (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds, $"{Path.GetFileName(file)}:{line}");
    }

    // ------------------------------------------------------- saved passwords

    /// <summary>
    /// The Credential Manager prefix this app instance uses instead of
    /// <c>ssh:</c>, unique per test folder, so the user's own credentials are
    /// never read or written; everything under it is deleted on dispose.
    /// </summary>
    public string CredentialPrefix => PrefixFor(Directory_);

    private static string PrefixFor(string directory) => $"ssh-test-{Path.GetFileName(directory)}:";

    /// <summary>The app's saved password for a target, read under this instance's prefix.</summary>
    public string? SavedPassword(string target) => WithPrefix(CredentialPrefix, () => Ssh.App.SavedPasswords.Read(target));

    /// <summary>Saves a password as the app would, under this instance's prefix.</summary>
    public void SavePassword(string target, string password) => SavePasswordFor(Directory_, target, password);

    /// <summary>Saves a password for an app not started yet in <paramref name="directory"/> (deleted on its dispose).</summary>
    public static void SavePasswordFor(string directory, string target, string password) =>
        WithPrefix(PrefixFor(directory), () => { Ssh.App.SavedPasswords.Write(target, password); return (string?)null; });

    /// <summary>Whether a password is stored for the app in <paramref name="directory"/>.</summary>
    public static bool HasPasswordFor(string directory, string target) =>
        WithPrefix(PrefixFor(directory), () => Ssh.App.SavedPasswords.Read(target) is not null);

    private static T WithPrefix<T>(string prefix, Func<T> action)
    {
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", prefix);
        try
        {
            return action();
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }

    /// <summary>Deletes the saved passwords under a prefix: all of them, or those last written before a time.</summary>
    internal static void DeleteCredentials(string prefix, DateTime? before = null)
    {
        if (!CredEnumerate(prefix + "*", 0, out int count, out IntPtr list))
        {
            return;
        }

        try
        {
            var names = new List<string>();
            for (int i = 0; i < count; i++)
            {
                IntPtr credential = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                // CREDENTIALW: Flags, Type, TargetName (pointer-aligned), Comment, LastWritten.
                if (before is { } limit && DateTime.FromFileTimeUtc(Marshal.ReadInt64(credential, 24)) >= limit)
                {
                    continue;
                }

                names.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(credential, 8))!);
            }

            foreach (string name in names.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
            {
                _ = CredDelete(name, 1, 0);
            }
        }
        finally
        {
            CredFree(list);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredEnumerate(string filter, int flags, out int count, out IntPtr credentials);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    /// <summary>One report line, or why that one read could not be made.</summary>
    private static string ReadLine(string what, Func<string> read)
    {
        try
        {
            return $"{what}: {read()}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"{what}: (not available: {ex.GetType().Name})";
        }
    }

    /// <summary>A process name for the report; a process that has exited says so instead of throwing.</summary>
    private static string ProcessName(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // ArgumentException: no such process (it exited since the read);
            // InvalidOperationException: it exited before ProcessName; Win32Exception: no access.
            return $"(not available: {ex.GetType().Name})";
        }
    }
}

/// <summary>
/// One tab's native terminal: text through UI Automation, typing and mouse
/// through window messages posted to the terminal's own window.
/// </summary>
internal sealed class Term
{
    private static readonly Dictionary<(int Process, IntPtr Hwnd), Term> Known = [];
    private readonly AutomationElement _element;

    private Term(AutomationElement element)
    {
        _element = element;
        Hwnd = new IntPtr(element.Current.NativeWindowHandle);
    }

    public IntPtr Hwnd { get; }

    public AutomationElement Element => _element;

    /// <summary>
    /// The same Term for the same window of the same process, so tests can
    /// compare tabs: a window handle alone is reused by Windows after a process
    /// ends, and a later test's app could get a dead Term (vetting K-12).
    /// </summary>
    public static Term For(AutomationElement element)
    {
        var hwnd = new IntPtr(element.Current.NativeWindowHandle);
        (int Process, IntPtr Hwnd) key = (element.Current.ProcessId, hwnd);
        lock (Known)
        {
            if (!Known.TryGetValue(key, out Term? term))
            {
                term = new Term(element);
                Known[key] = term;
            }

            return term;
        }
    }

    private TextPattern Pattern => (TextPattern)_element.GetCurrentPattern(TextPattern.Pattern);

    /// <summary>
    /// Everything the terminal holds, one line per row. UI Automation pads
    /// every row with spaces to the full width; those are trimmed.
    /// </summary>
    public string Text() => string.Join(
        '\n',
        ReadWhole(Pattern.DocumentRange.GetText(-1)).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.TrimEnd()));

    private static string ReadWhole(string text)
    {
        AppDriver.ReadText(text.Length);
        return text;
    }

    /// <summary>The selection the control is showing, read without clearing it.</summary>
    public string SelectionText()
    {
        try
        {
            return string.Join(
                '\n',
                Pattern.GetSelection()
                    .Select(range => range.GetText(-1).TrimEnd('\r', '\n'))
                    .Where(text => text.Length > 0));
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
        catch (ElementNotAvailableException)
        {
            return string.Empty;
        }
    }

    /// <summary>Only the rows the terminal is showing; cheap for polling.</summary>
    public string VisibleText()
    {
        string[] ranges = [.. Pattern.GetVisibleRanges().Select(range => range.GetText(-1))];
        string text = string.Join('\n', ranges);
        AppDriver.ReadText(text.Length);
        return string.Join(
            '\n',
            text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
                .Split('\n')
                .Select(line => line.TrimEnd()));
    }

    public Task<bool> ContainsAsync(string marker) => Task.FromResult(Text().Contains(marker, StringComparison.Ordinal));

    public async Task WaitForAsync(string marker, TimeSpan? timeout = null)
    {
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        bool timedOut = false;
        try
        {
            var watch = Stopwatch.StartNew();
            TimeSpan limit = timeout ?? TimeSpan.FromSeconds(15);
            int[] delays = AppDriver.WaitDelays;
            int poll = 0;
            while (watch.Elapsed < limit)
            {
                bool found = VisibleText().Contains(marker, StringComparison.Ordinal);
                if (!found && poll % 5 == 0)
                {
                    found = Text().Contains(marker, StringComparison.Ordinal);
                }

                if (found)
                {
                    return;
                }

                poll++;
                await Task.Delay(delays[Math.Min(poll - 1, delays.Length - 1)]);
            }

            string tail = string.Join('\n', Text().TrimEnd().Split('\n').TakeLast(15));
            throw new TimeoutException($"'{marker}' not in the terminal after {limit.TotalSeconds:0} s. Tail:\n{tail}");
        }
        catch (TimeoutException)
        {
            timedOut = true;
            throw;
        }
        finally
        {
            if (AppDriver.CountTime || WaitTrace.Path is not null)
            {
                long elapsed = (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                AppDriver.AddTime(ref AppDriver._terminalWaitMs, ref AppDriver._terminalWaitCount, elapsed);
                WaitTrace.Add("terminal", elapsed, marker, timedOut);
            }
        }
    }

    // ------------------------------------------------------------- input

    public Task TypeAsync(string text)
    {
        foreach (char c in text)
        {
            _ = PostMessage(Hwnd, WmChar, c, 1);
        }

        AppDriver.AddTime(ref AppDriver._inputDelayMs, ref AppDriver._inputDelayCount, 30);
        return Task.Delay(30);
    }

    public Task EnterAsync() => TypeAsync("\r");

    public Task CtrlAsync(char letter) => TypeAsync(((char)(char.ToUpperInvariant(letter) - '@')).ToString());

    /// <summary>
    /// Tab as a keyboard sends it: WM_KEYDOWN VK_TAB through the app's message
    /// loop, where WPF sees it before the terminal (unlike <see cref="TypeAsync"/>).
    /// </summary>
    public Task TabAsync() => KeyAsync(0x09, 0x0F);

    /// <summary>Esc as a key press (the control turns VK_ESCAPE into ESC).</summary>
    public Task EscapeAsync() => KeyAsync(0x1B, 0x01);

    /// <summary>
    /// A key press as a keyboard sends it: WM_KEYDOWN and WM_KEYUP with the
    /// scan code (and the extended-key bit for the navigation cluster),
    /// through the app's message loop, where WPF sees it before the terminal.
    /// </summary>
    public Task KeyAsync(int virtualKey, int scanCode, bool extended = false)
    {
        long down = 1 | ((long)scanCode << 16) | (extended ? 1L << 24 : 0);
        _ = PostMessage(Hwnd, WmKeyDown, virtualKey, (nint)down);
        _ = PostMessage(Hwnd, WmKeyUp, virtualKey, (nint)(down | 0xC0000000L));
        AppDriver.AddTime(ref AppDriver._inputDelayMs, ref AppDriver._inputDelayCount, 30);
        return Task.Delay(30);
    }

    public async Task RunAsync(string command)
    {
        await TypeAsync(command);
        await EnterAsync();
    }

    // ------------------------------------------------------------- mouse

    private const int MkLButton = 1;
    private const int MkShift = 4;
    private const int MkControl = 8;

    public async Task MouseAsync(uint message, double x, double y, int keys)
    {
        _ = PostMessage(Hwnd, message, keys, Point(x, y));
        await Task.Delay(15);
    }

    /// <summary>One press and release at a cell, through the control's own window.</summary>
    public async Task ClickAsync(double x, double y)
    {
        await MouseAsync(WmMouseMove, x, y, 0);
        await MouseAsync(WmLButtonDown, x, y, MkLButton);
        await MouseAsync(WmLButtonUp, x, y, 0);
    }

    /// <param name="quick">The second press and release are posted together, as
    /// a quick hand's are already queued when the app sees the press.</param>
    public async Task DoubleClickAsync(double x, double y, bool shift = false, bool quick = false)
    {
        int keys = shift ? MkShift : 0;
        await MouseAsync(WmMouseMove, x, y, keys);
        await MouseAsync(WmLButtonDown, x, y, keys | MkLButton);
        await MouseAsync(WmLButtonUp, x, y, keys);
        if (quick)
        {
            _ = PostMessage(Hwnd, WmLButtonDown, keys | MkLButton, Point(x, y));
        }
        else
        {
            await MouseAsync(WmLButtonDown, x, y, keys | MkLButton);
        }

        await MouseAsync(WmLButtonUp, x, y, keys);
    }

    /// <summary>
    /// The same press, release, press, release on the calling thread, for
    /// <see cref="AppDriver.HoldModifiersAsync"/>: no await can move its
    /// continuation to another thread.
    /// </summary>
    public void DoubleClickNow(double x, double y, bool shift = false)
    {
        int keys = shift ? MkShift : 0;
        PostMouse(WmMouseMove, x, y, keys);
        PostMouse(WmLButtonDown, x, y, keys | MkLButton);
        PostMouse(WmLButtonUp, x, y, keys);
        PostMouse(WmLButtonDown, x, y, keys | MkLButton);
        PostMouse(WmLButtonUp, x, y, keys);
    }

    private void PostMouse(uint message, double x, double y, int keys)
    {
        _ = PostMessage(Hwnd, message, keys, Point(x, y));
        Thread.Sleep(15);
    }

    public async Task DoubleClickAndDragAsync(double x, double y, double toX, double toY, bool shift = false)
    {
        int keys = shift ? MkShift : 0;
        await MouseAsync(WmMouseMove, x, y, keys);
        await MouseAsync(WmLButtonDown, x, y, keys | MkLButton);
        await MouseAsync(WmLButtonUp, x, y, keys);
        await MouseAsync(WmLButtonDown, x, y, keys | MkLButton);
        await MouseAsync(WmMouseMove, (x + toX) / 2, (y + toY) / 2, keys | MkLButton);
        await MouseAsync(WmMouseMove, toX, toY, keys | MkLButton);
        await MouseAsync(WmLButtonUp, toX, toY, keys);
    }

    public async Task ShiftDragAsync(double fromX, double fromY, double toX, double toY)
    {
        await MouseAsync(WmMouseMove, fromX, fromY, MkShift);
        await MouseAsync(WmLButtonDown, fromX, fromY, MkShift | MkLButton);
        await MouseAsync(WmMouseMove, (fromX + toX) / 2, (fromY + toY) / 2, MkShift | MkLButton);
        await MouseAsync(WmMouseMove, toX, toY, MkShift | MkLButton);
        await MouseAsync(WmLButtonUp, toX, toY, MkShift);
    }

    public async Task RightClickAsync(double x, double y, bool shift = false)
    {
        int keys = shift ? MkShift : 0;
        await MouseAsync(WmRButtonDown, x, y, keys | 2);
        await MouseAsync(WmRButtonUp, x, y, keys);
    }

    /// <summary>One wheel notch (up when <paramref name="up"/>) over the terminal's centre; the modifier is in the message.</summary>
    public Task WheelAsync(bool up, bool ctrl)
    {
        Rect bounds = _element.Current.BoundingRectangle; // wheel messages carry screen coordinates
        int keys = ((up ? 120 : -120) << 16) | (ctrl ? MkControl : 0);
        return MouseAsync(WmMouseWheel, bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2), keys);
    }

    /// <summary>
    /// Asks the terminal window the cursor question Windows sends before a real
    /// move: WM_SETCURSOR with wParam = the window and MAKELPARAM(HTCLIENT,
    /// WM_MOUSEMOVE). It does nothing else, so a test can see the app's cursor
    /// decision without a real pointer.
    /// </summary>
    public void AskCursor()
    {
        nint hitTest = (nint)((WmMouseMove << 16) | 1);
        _ = SendMessageTimeout(Hwnd, WmSetCursor, Hwnd, hitTest, SmtoBlock | SmtoAbortIfHung, 5_000, out _);
    }

    // ------------------------------------------------------- geometry

    /// <summary>Client rectangle (physical pixels) of the last occurrence of <paramref name="needle"/>.</summary>
    public Rect RectOf(string needle) => Measure(needle).Rect;

    /// <summary>
    /// Width of one cell, measured as the difference between the needle and
    /// the needle one character shorter: the control's text rectangles run a
    /// cell past the text, so dividing by the length is wrong.
    /// </summary>
    public double CellWidth(string needle) => Measure(needle).Cell;

    private (Rect Rect, double Cell) Measure(string needle)
    {
        TextPatternRange range = Pattern.DocumentRange.FindText(needle, backward: true, ignoreCase: false)
            ?? throw new InvalidOperationException($"'{needle}' is not in the terminal");
        Rect screen = Union(range.GetBoundingRectangles(), needle);
        TextPatternRange shorter = range.Clone();
        _ = shorter.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, -1);
        double cell = screen.Width - Union(shorter.GetBoundingRectangles(), needle).Width;
        if (cell <= 0)
        {
            cell = screen.Width / needle.Length;
        }

        var origin = new NativePoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
        _ = ScreenToClient(Hwnd, ref origin);
        return (new Rect(origin.X, origin.Y, screen.Width, screen.Height), cell);
    }

    private static Rect Union(Rect[] rects, string needle)
    {
        if (rects.Length == 0)
        {
            throw new InvalidOperationException($"'{needle}' is not visible");
        }

        Rect all = rects[0];
        foreach (Rect more in rects.Skip(1))
        {
            all.Union(more);
        }

        return all;
    }

    /// <summary>Client coordinates of the centre of the cell <paramref name="offset"/> columns into <paramref name="needle"/>.</summary>
    public (double X, double Y) CellCenter(string needle, int offset)
    {
        (Rect rect, double cell) = Measure(needle);
        return (rect.X + ((offset + 0.5) * cell), rect.Y + (rect.Height / 2));
    }

    /// <summary>
    /// The centre of a cell on the row the terminal is showing. Unlike
    /// <see cref="CellCenter"/> this uses the visible row, because UI Automation's
    /// text rectangles are one row low once the buffer is scrolled.
    /// </summary>
    public (double X, double Y) VisibleCellCenter(string needle, int offset)
    {
        (Rect rect, double cell) = Measure(needle);
        string[] rows = VisibleText().Split('\n');
        int row = Array.FindLastIndex(rows, line => line.Contains(needle, StringComparison.Ordinal));
        if (row < 0)
        {
            throw new InvalidOperationException($"'{needle}' is not visible");
        }

        // The line's own height: the control's height over its rows also
        // spreads the unused pixels under the last row over every row, which
        // put row 39 18 px low at 150% (gate 694).
        return (rect.X + ((offset + 0.5) * cell), (row + 0.5) * rect.Height);
    }

    /// <summary>A capture of the row the terminal is showing that holds <paramref name="needle"/>.</summary>
    public TerminalPixels CaptureVisible(string needle)
    {
        (Rect rect, double cellWidth) = Measure(needle);
        string[] rows = VisibleText().Split('\n');
        int row = Array.FindLastIndex(rows, line => line.Contains(needle, StringComparison.Ordinal));
        if (row < 0)
        {
            throw new InvalidOperationException($"'{needle}' is not visible");
        }

        return TerminalPixels.Capture(Hwnd, rect.X, row * rect.Height, cellWidth, rect.Height);
    }

    /// <summary>
    /// A capture of the rendered terminal. <paramref name="reference"/> is
    /// text known to start at (<paramref name="column"/>, <paramref name="row"/>)
    /// of the screen; it fixes the cell grid.
    /// </summary>
    public Task<TerminalPixels> CaptureAsync(string reference, int column, int row)
    {
        (Rect rect, double width) = Measure(reference);
        return Task.FromResult(TerminalPixels.Capture(Hwnd, rect.X - (column * width), rect.Y - (row * rect.Height), width, rect.Height));
    }

    private static nint Point(double x, double y) => (nint)((((int)y & 0xFFFF) << 16) | ((int)x & 0xFFFF));

    public const uint WmMouseMove = 0x200;
    public const uint WmLButtonDown = 0x201;
    public const uint WmLButtonUp = 0x202;
    public const uint WmRButtonDown = 0x204;
    public const uint WmRButtonUp = 0x205;
    public const uint WmMouseWheel = 0x20A;
    private const uint WmSetCursor = 0x00000020;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint WmKeyDown = 0x100;
    private const uint WmKeyUp = 0x101;
    private const uint WmChar = 0x102;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint
    {
        public int X;
        public int Y;
    }

    // The W entry point: without a CharSet .NET binds PostMessageA, and Windows
    // converts a posted WM_CHAR through the ANSI code page (U+20AC arrived as
    // 0xAC, 2026-12-13).
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hwnd, uint message, IntPtr wParam, nint lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);
}

/// <summary>Pixels of the rendered terminal window (PrintWindow with full content, so DirectX output is included).</summary>
internal sealed class TerminalPixels
{
    private readonly byte[] _bgra;
    private readonly int _stride;
    private readonly double _left;
    private readonly double _top;
    private readonly double _cellWidth;
    private readonly double _cellHeight;

    private TerminalPixels(byte[] bgra, int width, int height, double left, double top, double cellWidth, double cellHeight)
    {
        _bgra = bgra;
        Width = width;
        Height = height;
        _stride = width * 4;
        _left = left;
        _top = top;
        _cellWidth = cellWidth;
        _cellHeight = cellHeight;
    }

    public int Width { get; }

    public int Height { get; }

    public double CellWidth => _cellWidth;

    /// <summary>Saves the capture as PNG (for looking at a failure).</summary>
    public void Save(string path)
    {
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(Width, Height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, _bgra, _stride);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(path);
        encoder.Save(file);
    }

    public override string ToString() => $"{Width}x{Height} px, origin ({_left:0.0}, {_top:0.0}), cell {_cellWidth:0.00}x{_cellHeight:0.00}";

    /// <summary>Whole cells across the capture.</summary>
    public int Columns => (int)((Width - _left) / _cellWidth);

    /// <summary>The colour at the centre of a cell, as #RRGGBB.</summary>
    public string Cell(int column, int row) => At((int)(_left + ((column + 0.5) * _cellWidth)), (int)(_top + ((row + 0.5) * _cellHeight)));

    /// <summary>The capture as a PNG in <c>SSH_KEY_TRACE_DIR</c>, for a failure message; the path or a note.</summary>
    public string SaveForFailure(string what)
    {
        if (Environment.GetEnvironmentVariable("SSH_KEY_TRACE_DIR") is not { Length: > 0 } traceDir)
        {
            return "(no capture: SSH_KEY_TRACE_DIR is not set)";
        }

        Directory.CreateDirectory(traceDir);
        string path = Path.Combine(traceDir, $"capture-{what}-{DateTime.Now:HHmmss.fff}.png");
        Save(path);
        return path;
    }

    /// <summary>Where the cells were measured, for a failure message.</summary>
    public string Geometry => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"cells from ({_left:F1}, {_top:F1}), {_cellWidth:F2} x {_cellHeight:F2} px, client {Width} x {Height}");

    /// <summary>Every colour inside a cell (for glyph checks).</summary>
    public IEnumerable<string> CellPixels(int column, int row)
    {
        for (int y = (int)(_top + (row * _cellHeight)); y < (int)(_top + ((row + 1) * _cellHeight)); y++)
        {
            for (int x = (int)(_left + (column * _cellWidth)); x < (int)(_left + ((column + 1) * _cellWidth)); x++)
            {
                yield return At(x, y);
            }
        }
    }

    /// <summary>Every colour in a rectangle of the capture, in client pixels.</summary>
    public IEnumerable<string> Pixels(int left, int top, int width, int height)
    {
        for (int y = Math.Max(0, top); y < Math.Min(Height, top + height); y++)
        {
            for (int x = Math.Max(0, left); x < Math.Min(Width, left + width); x++)
            {
                yield return At(x, y);
            }
        }
    }

    private int _lastColour = -1;
    private string _lastText = string.Empty;

    /// <summary>Neighbours mostly have one colour: they share its text, or a full screen makes a string for every pixel.</summary>
    private string At(int x, int y)
    {
        int i = (y * _stride) + (x * 4);
        int colour = (_bgra[i + 2] << 16) | (_bgra[i + 1] << 8) | _bgra[i];
        if (colour != _lastColour)
        {
            (_lastColour, _lastText) = (colour, $"#{colour:X6}");
        }

        return _lastText;
    }

    public static TerminalPixels Capture(IntPtr hwnd, double left, double top, double cellWidth, double cellHeight)
    {
        _ = GetClientRect(hwnd, out NativeRect client);
        int width = client.Right - client.Left;
        int height = client.Bottom - client.Top;
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr memory = CreateCompatibleDC(screen);
        IntPtr bitmap = CreateCompatibleBitmap(screen, width, height);
        IntPtr old = SelectObject(memory, bitmap);
        try
        {
            // A picture that was not taken is all black, which a check for a dark background would pass on. A wait asks again (WaitAsync).
            if (!PrintWindow(hwnd, memory, 2 /* PW_RENDERFULLCONTENT */))
            {
                throw new ElementNotAvailableException($"the window 0x{hwnd:X} gave no picture");
            }

            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height, // top-down
                Planes = 1,
                BitCount = 32,
            };
            byte[] pixels = new byte[width * height * 4];
            _ = SelectObject(memory, old);
            if (GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref header, 0) == 0)
            {
                throw new ElementNotAvailableException($"the picture of the window 0x{hwnd:X} ({width} x {height}) could not be read");
            }

            return new TerminalPixels(pixels, width, height, left, top, cellWidth, cellHeight);
        }
        finally
        {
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

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BitmapInfoHeader info, uint usage);
}
