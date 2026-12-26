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
/// Drives the real Ssh.App.exe for the acceptance tests. WPF controls go
/// through UI Automation patterns. The native terminal is read through its
/// UI Automation TextPattern and driven with window messages posted to its
/// own window: no SendInput, so the user's keyboard and mouse are never
/// touched. The app gets a temporary known_hosts (recent.json is restored by
/// the tests).
/// </summary>
internal sealed class AppDriver : IAsyncDisposable
{
    private static int _traceCounter;
    private static int _chordMarker;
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
    internal static long _inputDelayMs;
    internal static long _inputDelayCount;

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
    private string _instanceName = string.Empty;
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

    private const string WindowProperty = "GlitchPipe.Window";
    private const uint GwOwner = 4;

    [DllImport("user32.dll", EntryPoint = "GetPropW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hwnd, string name);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>The app's window number property on a native window, or 0.</summary>
    public static int WindowNumber(IntPtr hwnd) => hwnd == IntPtr.Zero ? 0 : unchecked((int)GetProp(hwnd, WindowProperty).ToInt64());

    /// <summary>The process's visible top-level windows that carry a window number, by number.</summary>
    public IntPtr[] AppWindowHandles()
    {
        uint mine = (uint)_process.Id;
        var found = new List<IntPtr>();
        _ = EnumWindows(
            (hwnd, unused) =>
            {
                _ = GetWindowThreadProcessId(hwnd, out uint process);
                if (process == mine && IsWindowVisibleNative(hwnd) && WindowNumber(hwnd) > 0)
                {
                    found.Add(hwnd);
                }

                return true;
            },
            IntPtr.Zero);
        return [.. found.OrderBy(WindowNumber)];
    }

    /// <summary>A driver for another window of the same app: same process, folder and trace; dispose does nothing.</summary>
    public AppDriver InWindow(IntPtr hwnd) => new(_process, Directory_, hwnd, _keyTracePath);

    /// <summary>Waits for exactly one new app window beyond <paramref name="before"/> and returns its driver.</summary>
    public async Task<AppDriver> WaitNewAppWindowAsync(IReadOnlyCollection<IntPtr> before, string what)
    {
        IntPtr[] fresh = [];
        await WaitAsync(() => (fresh = [.. AppWindowHandles().Except(before)]).Length == 1, TimeSpan.FromSeconds(15), what);
        return InWindow(fresh[0]);
    }

    /// <summary>The window's outer rectangle in screen pixels.</summary>
    public Rect WindowRect()
    {
        if (!GetWindowRect(_hwnd, out ScreenRect rect))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    /// <summary>The work area of the window's monitor, in screen pixels.</summary>
    public Rect WorkArea() => WorkAreaOf(MonitorFromWindow(_hwnd, MonitorDefaultToNearest));

    /// <summary>The work area of the monitor under a screen point, in screen pixels.</summary>
    public static Rect WorkAreaAt(Point screenPixels)
    {
        var point = new CursorPoint { X = (int)Math.Round(screenPixels.X), Y = (int)Math.Round(screenPixels.Y) };
        return WorkAreaOf(MonitorFromPoint(point, MonitorDefaultToNearest));
    }

    private static Rect WorkAreaOf(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new Rect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
    }

    /// <summary>The window's DPI scale (1.0 at 96 DPI).</summary>
    public double Scale() => GetDpiForWindow(_hwnd) / 96.0;

    /// <summary>Places and sizes the window in screen pixels, without changing z-order or activating it.</summary>
    public void Place(Rect pixels)
    {
        const uint NoZOrderNoActivate = 0x0004 | 0x0010;
        if (!SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                (int)Math.Round(pixels.Left),
                (int)Math.Round(pixels.Top),
                (int)Math.Round(pixels.Width),
                (int)Math.Round(pixels.Height),
                NoZOrderNoActivate))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    /// <summary>Every visible top-level window of the process whose automation id is <paramref name="automationId"/>.</summary>
    public AutomationElement[] TopLevelWithId(string automationId)
    {
        uint mine = (uint)_process.Id;
        var found = new List<AutomationElement>();
        _ = EnumWindows(
            (hwnd, unused) =>
            {
                _ = GetWindowThreadProcessId(hwnd, out uint process);
                if (process != mine || !IsWindowVisibleNative(hwnd))
                {
                    return true;
                }

                try
                {
                    AutomationElement element = AutomationElement.FromHandle(hwnd);
                    if (element.Current.AutomationId == automationId)
                    {
                        found.Add(element);
                    }
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
                {
                    // closed while enumerating
                }

                return true;
            },
            IntPtr.Zero);
        return [.. found];
    }

    /// <summary>The window's owner (GW_OWNER), or zero.</summary>
    public static IntPtr OwnerOf(IntPtr hwnd) => GetWindow(hwnd, GwOwner);

    /// <summary>True when <paramref name="child"/> is a child (at any depth) of <paramref name="parent"/>.</summary>
    public static bool IsChildOf(IntPtr parent, IntPtr child) => parent != IntPtr.Zero && child != IntPtr.Zero && IsChild(parent, child);

    /// <summary>The desktop's foreground window, or zero.</summary>
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>
    /// A plain topmost window of the test's own process (another program, to the
    /// app) over <paramref name="pixels"/>, never activated; disposing closes it.
    /// </summary>
    public static IDisposable ForeignWindowOver(Rect pixels)
    {
        var ready = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            IntPtr hwnd = CreateWindowEx(
                0x8 | 0x80 | 0x08000000, // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                "STATIC", "another program", unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
                (int)pixels.Left, (int)pixels.Top, (int)pixels.Width, (int)pixels.Height,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                ready.SetException(new Win32Exception(Marshal.GetLastWin32Error()));
                return;
            }

            ready.SetResult(GetCurrentThreadId());
            while (GetMessage(out NativeMessage message, IntPtr.Zero, 0, 0) > 0)
            {
                _ = DispatchMessage(ref message);
            }

            _ = DestroyWindow(hwnd);
        }) { IsBackground = true };
        thread.Start();
        uint id = ready.Task.GetAwaiter().GetResult();
        return new ForeignWindow(id, thread);
    }

    private sealed class ForeignWindow(uint thread, Thread pump) : IDisposable
    {
        public void Dispose()
        {
            _ = PostThreadMessage(thread, 0x12 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            _ = pump.Join(TimeSpan.FromSeconds(5));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out NativeMessage message, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    /// <summary>Posts a mouse move at client coordinates <paramref name="x"/>, <paramref name="y"/>.</summary>
    public static void PostMove(IntPtr hwnd, int x, int y) => _ = PostMessage(hwnd, WmMouseMove, 0, Point(x, y));

    /// <summary>
    /// The main window as UI Automation finds it now. The element captured at
    /// start can go stale after a modal dialog: its tree then answers with
    /// unnamed placeholders and finds nothing, while this same HWND's fresh
    /// element still holds the real content (round two: the drawer button was
    /// there, at the same bounds, while the cached tree had lost it).
    /// </summary>
    private AutomationElement LiveWindow() => AutomationElement.FromHandle(MainWindowHandle);

    /// <summary>Starts the exe again with the same instance name and app data; returns its exit code.</summary>
    public async Task<int> StartSecondCopyAsync(params string[] args)
    {
        var info = new ProcessStartInfo(_exe) { UseShellExecute = false };
        foreach (string argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment[Ssh.App.SingleInstance.NameVariable] = _instanceName;
        info.Environment["SSH_KNOWN_HOSTS"] = Path.Combine(Directory_, "known_hosts");
        info.Environment["SSH_RDP_KNOWN_HOSTS"] = Path.Combine(Directory_, "rdp_known_hosts");
        info.Environment["SSH_SESSIONS"] = Path.Combine(Directory_, "sessions.json");
        info.Environment["SSH_SETTINGS"] = Path.Combine(Directory_, "settings.json");
        info.Environment["SSH_WINDOW"] = Path.Combine(Directory_, "window.json");
        // Every app under test sees Windows dark and not in high contrast, whatever
        // this desktop is set to; a test writes another word to the file, before
        // the start or while the app runs.
        string windowsTheme = Path.Combine(Directory_, "windows-theme.txt");
        if (!File.Exists(windowsTheme))
        {
            File.WriteAllText(windowsTheme, "dark");
        }

        info.Environment["SSH_WINDOWS_THEME"] = windowsTheme;
        info.Environment["SSH_AUTH_SOCK"] = $@"\\.\pipe\fkshh-no-agent-{Guid.NewGuid():N}";
        info.Environment["SSH_CONFIG"] = Path.Combine(Directory_, "config");
        info.Environment["SSH_PUTTY_SESSIONS"] = $@"Software\GlitchPipeTests\NoPutty-{new DirectoryInfo(Directory_).Name}";
        info.Environment["SSH_SECURECRT_CONFIG"] = Path.Combine(Directory_, "securecrt-none");
        info.Environment["SSH_KEY_DIR"] = Path.Combine(Directory_, "keys");
        info.Environment["SSH_RECENT"] = Path.Combine(Directory_, "recent.json");
        info.Environment["SSH_RECENT_SESSIONS"] = Path.Combine(Directory_, "recent-sessions.json");
        info.Environment["SSH_FAVOURITES"] = Path.Combine(Directory_, "favourites.json");
        info.Environment["SSH_CREDENTIAL_PREFIX"] = PrefixFor(Directory_);
        info.Environment["SSH_CRASH_DIR"] = Path.Combine(Directory_, "crash");
        string filesHome = Path.Combine(Directory_, "files");
        System.IO.Directory.CreateDirectory(filesHome);
        info.Environment["SSH_FILES_HOME"] = filesHome;
        info.Environment["SSH_EDIT_DIR"] = Path.Combine(Directory_, "edit");
        info.Environment["SSH_VIEW_DIR"] = Path.Combine(Directory_, "view");
        using Process second = Process.Start(info) ?? throw new InvalidOperationException("the second copy did not start");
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

    /// <summary>Host-key prompts ConnectAsync answered with Yes.</summary>
    public int HostKeyPrompts { get; private set; }

    public static async Task<AppDriver> StartAsync(
        string exe,
        string directory,
        IDictionary<string, string>? env = null,
        bool clipboardNoticed = true,
        string? testName = null,
        IReadOnlyList<string>? args = null)
    {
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
        string instanceName = "test-" + Guid.NewGuid().ToString("N");
        info.Environment[Ssh.App.SingleInstance.NameVariable] = instanceName;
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
        Process process = Process.Start(info) ?? throw new InvalidOperationException("app did not start");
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
        driver._instanceName = instanceName;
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
                    // An app that has already ended (the crash seam ends it a second
                    // after its window is up) has no first screen to wait for.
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

    /// <summary>
    /// An element of the app's main window or of one of its popups. A popup is
    /// a top-level window of its own, so UI Automation finds it under the
    /// desktop root, not under the main window.
    /// </summary>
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
        ["AgentForwardingCheck"] = "SettingsPageConnections",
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

    private static readonly HashSet<string> FormElementIds =
    [
        "AdvancedButton", "AuthCombo", "CancelDialogButton", "CompressionCombo", "ConnectButton",
        "EnvironmentField", "FontCombo", "EditForwardsButton", "FormFolder", "FormName", "FormTitle", "KeepAliveField",
        "LoginCommandsField", "KeyPathField", "MessageLine", "OwnWindowCheck", "PasswordField", "PortField", "ProtocolCombo", "ProxyField",
        "SaveSessionButton", "StartupCheck", "TargetField", "TerminalCombo", "UserField", "UserModeCombo", "X11Field",
        "HostKeyState", "HostKeyStateRow", "ForgetHostKeysButton",
    ];

    /// <summary>A test may only touch a form element while its dialog is open; nothing opens it implicitly.</summary>
    private void GuardFormElement(string automationId)
    {
        if (FormElementIds.Contains(automationId) && Find("ConnectDialog") is null)
        {
            throw new InvalidOperationException($"{automationId}: the connection dialog is not open");
        }
    }

    /// <summary>The user's route to a new connection: + then the drawer's New Session when there are sessions.</summary>
    public async Task OpenNewConnectionAsync()
    {
        Invoke("NewTabButton");
        if (IsShown("SessionDrawer"))
        {
            await WaitAsync(() => IsShown("DrawerNewSession"), TimeSpan.FromSeconds(5), "the drawer's New Session");
            Invoke("DrawerNewSession");
        }

        await WaitAsync(() => Find("ConnectDialog") is not null, TimeSpan.FromSeconds(10), "the connection dialog");
    }

    /// <summary>The status line's Edit Session… opens the dialog for an ended tab.</summary>
    public async Task EditSessionAsync()
    {
        Invoke("StatusEditSession");
        await WaitAsync(() => Find("ConnectDialog") is not null, TimeSpan.FromSeconds(10), "the dialog from Edit Session");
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

    /// <summary>How many connection-dialog top-level windows exist.</summary>
    public int ConnectDialogCount()
    {
        int count = 0;
        foreach (IntPtr hwnd in TopLevelWindows())
        {
            try
            {
                if (AutomationElement.FromHandle(hwnd).Current.AutomationId == "ConnectDialog")
                {
                    count++;
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
            {
                // closed while counting
            }
        }

        return count;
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


    public AutomationElement? FindListItem(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    public AutomationElement? FindButton(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    public void InvokeButton(string name)
    {
        AutomationElement button = FindButton(name)
            ?? throw new InvalidOperationException($"button {name} not found");
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    public void SelectAuth(string name)
    {
        SelectCombo("AuthCombo", name);
    }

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

    public void Toggle(string name)
    {
        AutomationElement button = FindButton(name)
            ?? throw new InvalidOperationException($"toggle {name} not found");
        ((TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
    }


    public void SelectDataItem(string name)
    {
        AutomationElement item = FindDataItem(name)
            ?? throw new InvalidOperationException($"data item {name} not found");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    }

    /// <summary>The × buttons on screen: only the active tab's pill shows one (PLAN.md 7).</summary>
    /// <summary>
    /// The pills' × buttons on screen, searched in the strips, where the pills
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

    /// <summary>
    /// Opens an element's context menu with the Menu key, posted to the app's
    /// own window after UI Automation focuses the element (no OS input).
    /// </summary>
    /// <summary>A real press-and-release posted to the main window, for a click on a screen that has no invokable control.</summary>
    public async Task ClickMainAsync(double x, double y)
    {
        IntPtr hwnd = _hwnd;
        _ = PostMessage(hwnd, 0x0200, 0, Point(x, y));
        _ = PostMessage(hwnd, 0x0201, 1, Point(x, y));
        _ = PostMessage(hwnd, 0x0202, 0, Point(x, y));
    }

    /// <summary>
    /// A right-click on the title bar's free space, as Windows reports it to the
    /// window: WM_NCRBUTTONDOWN and WM_NCRBUTTONUP on HTCAPTION, posted (no OS input).
    /// </summary>
    public System.Windows.Point PostTitleBarRightClick(double across = 0.5)
    {
        IntPtr hwnd = _hwnd;
        Rect bounds = Window.Current.BoundingRectangle;
        var at = new System.Windows.Point(Math.Round(bounds.Left + (bounds.Width * across)), Math.Round(bounds.Top + 8));
        nint point = Point(at.X, at.Y);
        _ = PostMessage(hwnd, 0x00A4, 2, point);
        _ = PostMessage(hwnd, 0x00A5, 2, point);
        return at;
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

    /// <summary>A menu item of this process's open context menu (a popup window of its own).</summary>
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

    /// <summary>
    /// The pixels of one UI Automation element, in its bounding rectangle, as
    /// #RRGGBB. PrintWindow renders the window's full content even when another
    /// window covers it (no OS input, nothing brought to the front).
    /// </summary>
    public (int Width, int Height, IReadOnlyList<string> Pixels) ElementPixels(AutomationElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        Rect bounds = element.Current.BoundingRectangle;
        int width = (int)Math.Round(bounds.Width);
        int height = (int)Math.Round(bounds.Height);
        if (width < 1 || height < 1)
        {
            throw new InvalidOperationException($"element has no pixels: {bounds}");
        }

        IntPtr hwnd = WindowOf(element);
        var origin = new NativePoint
        {
            X = (int)Math.Round(bounds.X),
            Y = (int)Math.Round(bounds.Y),
        };
        if (!ScreenToClient(hwnd, ref origin))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        TerminalPixels shot = TerminalPixels.Capture(hwnd, origin.X, origin.Y, width, height);
        return (width, height, [.. shot.Pixels(origin.X, origin.Y, width, height)]);
    }

    /// <summary>The client pixels of one of the app's own top-level windows, as #RRGGBB.</summary>
    public static (int Width, int Height, IReadOnlyList<string> Pixels) WindowPixels(IntPtr hwnd)
    {
        TerminalPixels shot = TerminalPixels.Capture(hwnd, 0, 0, 1, 1);
        return (shot.Width, shot.Height, [.. shot.Pixels(0, 0, shot.Width, shot.Height)]);
    }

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
    /// Drags an element: a press at its centre, eight moves 15 ms apart and a
    /// release <paramref name="dx"/>/<paramref name="dy"/> screen pixels away,
    /// posted as client coordinates to the top-level window that holds it — the
    /// drawer's rows live in a popup of their own (never OS input).
    /// </summary>
    /// <param name="whileHeld">Runs after the moves, with the button still
    /// down, before the release. It may take up to <see cref="DragHeldLimit"/>;
    /// its own failure is the drag's failure, and the button is released
    /// either way.</param>
    public async Task DragAsync(AutomationElement element, double dx, double dy = 0, Func<Task>? whileHeld = null, bool horizontalFirst = false)
    {
        (IntPtr hwnd, NativePoint start, NativePoint end) = ClientPoints(element, dx, dy);
        // Every step on one dedicated thread, as HoldModifiersAsync's are: an
        // await between SetCapture and ReleaseCapture would move the capture to
        // another thread and drop it (vetting K-11).
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                DragOnOneThread(hwnd, start, end, whileHeld, horizontalFirst);
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "acceptance drag",
        };
        thread.Start();
        // The thread bounds its mid-drag step itself (DragHeldLimit) and then
        // releases the button, so this outlasts it: a timeout here means the
        // posting itself hung, and the callback's own failure is never replaced
        // by it (vetting V34-9).
        TimeSpan limit = DragHeldLimit + TimeSpan.FromSeconds(30);
        try
        {
            await done.Task.WaitAsync(limit); // the drag's own failure, the callback's included
        }
        catch (TimeoutException) when (!done.Task.IsCompleted)
        {
            throw new TimeoutException($"the drag thread did not finish within {limit.TotalSeconds:0} s");
        }
    }

    /// <summary>How long a drag's mid-drag step may run before the drag gives up and releases the button.</summary>
    private static readonly TimeSpan DragHeldLimit = TimeSpan.FromMinutes(2);

    private static void DragOnOneThread(IntPtr hwnd, NativePoint start, NativePoint end, Func<Task>? whileHeld, bool horizontalFirst)
    {
        uint appThread = GetWindowThreadProcessId(hwnd, out _);
        uint dragThread = GetCurrentThreadId();
        bool attached = appThread != dragThread && AttachThreadInput(dragThread, appThread, true);
        bool released = false;
        try
        {
            _ = SetCapture(hwnd);
            _ = PostMessage(hwnd, WmMouseMove, 0, Point(start.X, start.Y));
            Thread.Sleep(15);
            _ = PostMessage(hwnd, WmLButtonDown, MkLButton, Point(start.X, start.Y));
            Thread.Sleep(15);
            if (horizontalFirst)
            {
                // A posted press is not held by WPF (Mouse.LeftButton reads the
                // real mouse, which is up), so the strip has no capture until
                // its first move past the drag distance. That move has to stay
                // inside the strip, as a user's first move does.
                int nudge = end.X >= start.X ? 20 : -20;
                _ = PostMessage(hwnd, WmMouseMove, MkLButton, Point(start.X + nudge, start.Y));
                Thread.Sleep(15);
            }

            // Eight moves 15 ms apart, as MoveAsync posts them.
            for (int step = 1; step <= 8; step++)
            {
                _ = PostMessage(
                    hwnd,
                    WmMouseMove,
                    MkLButton,
                    Point(start.X + ((end.X - start.X) * step / 8.0), start.Y + ((end.Y - start.Y) * step / 8.0)));
                Thread.Sleep(15);
            }

            if (whileHeld is not null)
            {
                Task held = whileHeld();
                try
                {
                    held.WaitAsync(DragHeldLimit).GetAwaiter().GetResult(); // its own failure, as it threw it
                }
                catch (TimeoutException) when (!held.IsCompleted)
                {
                    throw new TimeoutException(
                        $"the drag's mid-drag step did not finish within {DragHeldLimit.TotalSeconds:0} s; the button was released");
                }
            }

            _ = PostMessage(hwnd, WmLButtonUp, 0, Point(end.X, end.Y));
            released = true;
            Thread.Sleep(400); // the pills' 150 ms slide and the reorder
        }
        finally
        {
            // A mid-drag step that failed or ran out of time must not leave
            // the button down in the app for the next step or test.
            if (!released)
            {
                _ = PostMessage(hwnd, WmLButtonUp, 0, Point(end.X, end.Y));
            }

            _ = ReleaseCapture();
            if (attached)
            {
                _ = AttachThreadInput(dragThread, appThread, false);
            }
        }
    }

    /// <summary>
    /// The whole primary screen as a PNG in the temp folder, named after
    /// <paramref name="what"/>; returns the path, or a note when the capture
    /// fails. For a failure no trace explains: what was on screen where the test
    /// clicked. Never in <c>SSH_KEY_TRACE_DIR</c>: that goes into the run's zip,
    /// which anyone can download, and this is somebody's desktop.
    /// </summary>
    public static string ScreenShot(string what)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), $"screen-{what}-{DateTime.Now:HHmmss.fff}.png");
            System.Drawing.Rectangle bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
            }

            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or ArgumentException)
        {
            return $"(no screenshot: {ex.Message})";
        }
    }

    /// <summary>
    /// A plain click at an element's centre (press and release in place),
    /// then the pointer moves <paramref name="dx"/> screen pixels with no
    /// button held, as a hand heading for another control does.
    /// </summary>
    public async Task ClickThenHoverAsync(AutomationElement element, double dx)
    {
        (IntPtr hwnd, NativePoint start, NativePoint end) = ClientPoints(element, dx, 0);
        _ = PostMessage(hwnd, WmMouseMove, 0, Point(start.X, start.Y));
        await Task.Delay(15);
        _ = PostMessage(hwnd, WmLButtonDown, MkLButton, Point(start.X, start.Y));
        await Task.Delay(15);
        _ = PostMessage(hwnd, WmLButtonUp, 0, Point(start.X, start.Y));
        await Task.Delay(100);
        await MoveAsync(hwnd, start, end, 0);
        await Task.Delay(400); // as long as a drop would take
    }

    /// <summary>An element's centre and that point moved by (dx, dy), in the window's client pixels.</summary>
    private (IntPtr Hwnd, NativePoint Start, NativePoint End) ClientPoints(AutomationElement element, double dx, double dy)
    {
        ArgumentNullException.ThrowIfNull(element);
        Rect bounds = element.Current.BoundingRectangle;
        var start = new NativePoint
        {
            X = (int)Math.Round(bounds.X + (bounds.Width / 2)),
            Y = (int)Math.Round(bounds.Y + (bounds.Height / 2)),
        };
        var end = new NativePoint
        {
            X = (int)Math.Round(start.X + dx),
            Y = (int)Math.Round(start.Y + dy),
        };
        IntPtr hwnd = TopLevelAt(start);
        if (hwnd == IntPtr.Zero)
        {
            hwnd = _hwnd;
        }

        if (!ScreenToClient(hwnd, ref start) || !ScreenToClient(hwnd, ref end))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return (hwnd, start, end);
    }

    /// <summary>
    /// The app's topmost top-level window whose rectangle holds a screen point:
    /// a drawer row's press must go to the drawer's own popup, not the main
    /// window underneath it.
    /// </summary>
    private IntPtr TopLevelAt(NativePoint point)
    {
        uint mine = (uint)_process.Id;
        IntPtr found = IntPtr.Zero;
        _ = EnumWindows(
            (hwnd, unused) =>
            {
                _ = GetWindowThreadProcessId(hwnd, out uint process);
                if (process != mine || !GetWindowRect(hwnd, out ScreenRect rect))
                {
                    return true;
                }

                if (!IsWindowVisibleNative(hwnd))
                {
                    return true;
                }

                if (point.X < rect.Left || point.X >= rect.Right || point.Y < rect.Top || point.Y >= rect.Bottom)
                {
                    return true;
                }

                found = hwnd;
                return false; // EnumWindows walks the z-order from the top
            },
            IntPtr.Zero);
        return found;
    }

    /// <summary>The app's visible top-level windows other than the main one, in screen pixels.</summary>
    public List<Rect> OtherVisibleWindows()
    {
        uint mine = (uint)_process.Id;
        var found = new List<Rect>();
        _ = EnumWindows(
            (hwnd, unused) =>
            {
                _ = GetWindowThreadProcessId(hwnd, out uint process);
                if (process == mine && hwnd != MainWindowHandle && IsWindowVisibleNative(hwnd) &&
                    GetWindowRect(hwnd, out ScreenRect rect))
                {
                    found.Add(new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top));
                }

                return true;
            },
            IntPtr.Zero);
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out ScreenRect rect);

    /// <summary>Eight moves 15 ms apart from <paramref name="start"/> to <paramref name="end"/>.</summary>
    private static async Task MoveAsync(IntPtr hwnd, NativePoint start, NativePoint end, int buttons)
    {
        for (int i = 1; i <= 8; i++)
        {
            _ = PostMessage(
                hwnd,
                WmMouseMove,
                buttons,
                Point(start.X + ((end.X - start.X) * i / 8.0), start.Y + ((end.Y - start.Y) * i / 8.0)));
            await Task.Delay(15);
        }
    }

    public static void Click(AutomationElement element)
    {
        try
        {
            ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ElementNotAvailableException or Win32Exception)
        {
            // A native dialog button on a disconnected desktop cannot be
            // activated through UI Automation; BM_CLICK is a posted message to
            // the button's own window, the same technique the terminal uses.
            var hwnd = new IntPtr(element.Current.NativeWindowHandle);
            if (hwnd == IntPtr.Zero || !PostMessage(hwnd, 0x00F5, 0, 0))
            {
                throw;
            }
        }
    }

    /// <summary>The app's native MessageBox, if one is open.</summary>
    public AutomationElement? Dialog()
    {
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id),
            new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"));
        Query();
        IntPtr[] tops = TopLevelWindows();
        if (tops.Length > 1)
        {
            foreach (IntPtr top in tops)
            {
                if (top == MainWindowHandle)
                {
                    continue;
                }

                Query();
                try
                {
                    AutomationElement window = AutomationElement.FromHandle(top);
                    if (window.Current.ClassName == "#32770")
                    {
                        return window;
                    }
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
                {
                    // The window closed between enumeration and the handle query.
                }
            }
        }

        Query();
        return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition)
            ?? LiveWindow().FindFirst(TreeScope.Descendants, condition);
    }

    /// <summary>
    /// Fails when any visible top-level window of the app lies above the
    /// dialog: a sheet's or card's popup must stay behind a system dialog, not
    /// over it. Walks the z-order from the dialog upward and names the window
    /// that wins.
    /// </summary>
    public async Task AssertDialogOnTopAsync(AutomationElement dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        await Task.Delay(150); // the dialog's title bar and owner settle after it appears
        IntPtr hwnd = new(dialog.Current.NativeWindowHandle);
        uint mine = (uint)_process.Id;
        var above = new List<string>();
        for (IntPtr walk = GetWindow(hwnd, GwHwndPrev); walk != IntPtr.Zero; walk = GetWindow(walk, GwHwndPrev))
        {
            if (!IsWindowVisibleNative(walk))
            {
                continue;
            }

            _ = GetWindowThreadProcessId(walk, out uint process);
            if (process == mine)
            {
                above.Add(DescribeWindow(walk));
            }
        }

        Assert.AreEqual(
            0,
            above.Count,
            $"the system dialog {DescribeWindow(hwnd)} is not the app's topmost window; above it: {string.Join(", ", above)}");
    }

    private string DescribeWindow(IntPtr hwnd)
    {
        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        string topmost = (exStyle & WsExTopmost) != 0 ? ", topmost" : string.Empty;
        string main = hwnd == _hwnd ? ", main window" : string.Empty;
        return $"'{WindowClass(hwnd)}' '{WindowTitle(hwnd)}' (0x{hwnd:X}{topmost}{main})";
    }

    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x8;

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    private static string WindowClass(IntPtr hwnd)
    {
        var name = new char[256];
        int length = GetClassName(hwnd, name, name.Length);
        return new string(name, 0, Math.Max(0, length));
    }

    private static string WindowTitle(IntPtr hwnd)
    {
        var text = new char[256];
        int length = GetWindowText(hwnd, text, text.Length);
        return new string(text, 0, Math.Max(0, length));
    }

    private const uint GwHwndPrev = 3;

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, [Out] char[] text, int count);

    public async Task<AutomationElement> WaitDialogAsync(TimeSpan timeout)
    {
        AutomationElement? dialog = null;
        try
        {
            await WaitAsync(() => (dialog = Dialog()) is not null, timeout, "a dialog");
        }
        catch (TimeoutException ex)
        {
            string windows = string.Join("; ", AutomationElement.RootElement
                .FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id))
                .Cast<AutomationElement>()
                .Select(w => $"{w.Current.ClassName} '{w.Current.Name}'"));
            throw new TimeoutException($"{ex.Message}; the app's windows: {windows}", ex);
        }

        return dialog!;
    }

    public static string DialogText(AutomationElement dialog) => string.Join(
        ' ',
        dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(e => e.Current.Name));

    public static AutomationElement DialogButton(AutomationElement dialog, string name) =>
        dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, name)))
        ?? throw new InvalidOperationException(
            $"dialog button {name} not found in '{dialog.Current.Name}'; it has: " +
            string.Join(", ", dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Select(button => $"'{button.Current.Name}'")) +
            $"; text: {DialogText(dialog)}");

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

    public static async Task WaitAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        bool timedOut = false;
        try
        {
            var watch = Stopwatch.StartNew();
            int[] delays = [15, 25, 40, 60, 100, 150, 250];
            int poll = 0;
            while (watch.Elapsed < timeout)
            {
                try
                {
                    if (condition())
                    {
                        return;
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

                await Task.Delay(delays[Math.Min(poll++, delays.Length - 1)]);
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

    /// <summary>
    /// Sets the form's forwards the way a user does: Show Advanced if needed,
    /// the editor, Remove every existing row, add each line, Done. Throws with
    /// ForwardError's text when an Add is refused.
    /// </summary>
    public async Task SetFormForwardsAsync(params string[] lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        GuardFormElement("EditForwardsButton");
        if (Find("EditForwardsButton") is null)
        {
            Invoke("AdvancedButton");
            await WaitAsync(() => IsShown("EditForwardsButton"), TimeSpan.FromSeconds(10), "the advanced options");
        }

        Invoke("EditForwardsButton");
        await WaitAsync(() => Find("ForwardRows") is not null, TimeSpan.FromSeconds(10), "the forwards editor");

        while (CardRowCount() > 0)
        {
            int before = CardRowCount();
            AutomationElement remove = Get("ForwardRows").FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRemove"))
                ?? throw new InvalidOperationException("every row has its Remove");
            ((InvokePattern)remove.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await WaitAsync(() => CardRowCount() < before, TimeSpan.FromSeconds(10), "the removed row");
        }

        foreach (string line in lines)
        {
            int before = CardRowCount();
            SetValue("ForwardLineField", line);
            Invoke("ForwardAdd");
            try
            {
                await WaitAsync(() => CardRowCount() == before + 1, TimeSpan.FromSeconds(10), $"the row for {line}");
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(Text("ForwardError"));
            }
        }

        Invoke("ForwardDone");
        await WaitAsync(() => Find("ForwardRows") is null, TimeSpan.FromSeconds(10), "the form back after Done");
        await WaitAsync(() => FormForwardRows().Length == lines.Length, TimeSpan.FromSeconds(10), "the form's rows");
    }

    /// <summary>The form's forward rows, in order.</summary>
    public AutomationElement[] FormForwardRows() =>
        [.. Get("FormForwardsList").FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "FormForwardRow"))
            .Cast<AutomationElement>()];

    /// <summary>The card's rows, in order; empty while the card is not shown.</summary>
    public AutomationElement[] CardRows() =>
        Find("ForwardRows") is { } list
            ? [.. list.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRow"))
                .Cast<AutomationElement>()]
            : [];

    private int CardRowCount() => CardRows().Length;

    /// <summary>
    /// Fills the connect row, presses Connect and answers a host-key prompt
    /// with Yes if one appears. Returns the status line once it settles.
    /// </summary>
    public async Task<string> ConnectAsync(string target, string? password = null, string? keyPath = null, bool expectConnected = true)
    {
        SetValue("TargetField", target);
        if (password is not null)
        {
            SelectAuth("password");
            SetValue("PasswordField", password);
        }
        else
        {
            SelectAuth("key");
            await PickKeyAsync(keyPath!);
        }

        return await PressConnectAsync(expectConnected, target);
    }

    /// <summary>
    /// Picks a key file the way a user does: Browse… opens the Windows file
    /// dialog, the path goes into its file name box, Open.
    /// </summary>
    public async Task PickKeyAsync(string path, string browseButton = "BrowseKeyButton")
    {
        Invoke(browseButton);
        AutomationElement dialog = await WaitDialogAsync(TimeSpan.FromSeconds(10));
        await AssertDialogOnTopAsync(dialog);
        AutomationElement name = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "1148")))
            ?? throw new InvalidOperationException("the file dialog has no file name box");
        await TypeFileNameAsync(name, path);
        await CommitDialogAsync(name);
        await WaitAsync(() => Dialog() is null, TimeSpan.FromSeconds(10), "the file dialog to close");

        string shown = browseButton == "ImportBrowseButton" ? Text("ImportPathText") : ComboSelection("KeyPathField");
        Assert.AreEqual(path, shown, $"the app shows '{shown}' after picking '{path}'");
    }

    /// <summary>
    /// Saves to a file the way a user does: <paramref name="button"/> opens the
    /// Windows Save dialog, the path goes into its file name box, Save.
    /// </summary>
    public async Task SaveAsAsync(string path, string button)
    {
        string directory = Path.GetDirectoryName(path) ?? Directory_;
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string fixtureOut = Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out");
        string[] watched = [directory, documents, fixtureOut];
        Dictionary<string, FileStamp> before = SnapshotFiles(watched);
        Invoke(button);
        AutomationElement dialog = await WaitDialogAsync(TimeSpan.FromSeconds(10));
        await AssertDialogOnTopAsync(dialog);
        AutomationElement name = await FileNameBoxAsync(dialog, "1001");
        await TypeFileNameAsync(name, path);
        string folder = DialogFolder(dialog);
        await CommitDialogAsync(name);

        // A dialog that keeps its own default name, or ignores the typed name,
        // must fail here naming what it did save instead. The app writes the
        // file after the dialog closes, so wait for it.
        try
        {
            await WaitAsync(() => Dialog() is null, TimeSpan.FromSeconds(10), "the save dialog to close");
            await WaitAsync(() => File.Exists(path), TimeSpan.FromSeconds(10), $"the save dialog to save '{path}'");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}{WhereSaved(before, watched, folder)}", ex);
        }
    }

    /// <summary>
    /// Puts <paramref name="path"/> into a file dialog's name box the way a
    /// user does: select all, then one posted <c>WM_CHAR</c> per character.
    /// Typing raises the edit notifications that update the dialog's own copy
    /// of the name; setting the value through UI Automation does not do that
    /// on the build VM's Windows 11 26300, which saved its default name
    /// instead (2026-11-29).
    /// </summary>
    private static async Task TypeFileNameAsync(AutomationElement nameBox, string path)
    {
        IntPtr edit = EditWindowOf(nameBox);
        var value = (ValuePattern)nameBox.GetCurrentPattern(ValuePattern.Pattern);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _ = PostMessage(edit, EmSelectAll, 0, -1);
            await Task.Delay(30);
            // At a person's pace: since the build VM's 2026-12-01 update the
            // dialog's autocomplete, which pops up as the path is typed, drops
            // characters posted all at once.
            foreach (char character in path)
            {
                if (!PostMessage(edit, WmChar, (nint)character, 1))
                {
                    throw new InvalidOperationException($"posting '{character}' to the file name box failed");
                }

                await Task.Delay(10);
            }

            // A completion the autocomplete appended is selected after the
            // typed text; Delete removes it (and does nothing when there is none).
            _ = PostMessage(edit, 0x0100, 0x2E, 0x01530001); // WM_KEYDOWN VK_DELETE
            _ = PostMessage(edit, 0x0101, 0x2E, unchecked((nint)0xC1530001)); // WM_KEYUP VK_DELETE

            // Wait for the box to hold it, and keep holding it: a dialog that
            // fills in its own default a moment later must not win.
            try
            {
                await WaitAsync(() => value.Current.Value == path, TimeSpan.FromMilliseconds(600), "the typed file name");
                await Task.Delay(200);
                if (value.Current.Value == path)
                {
                    return;
                }
            }
            catch (TimeoutException)
            {
                // The dialog replaced the text; select all and type again.
            }
        }

        throw new TimeoutException(
            $"the file name box did not keep '{path}'; it holds '{value.Current.Value}'");
    }

    /// <summary>
    /// The window that takes the typed characters: the name box itself, or the
    /// Edit a combo box hosts (the file name box is a combo box on some builds).
    /// </summary>
    private static IntPtr EditWindowOf(AutomationElement nameBox)
    {
        IntPtr own = new(nameBox.Current.NativeWindowHandle);
        if (own != IntPtr.Zero && WindowClass(own) == "Edit")
        {
            return own;
        }

        IntPtr combo = own;
        if (combo == IntPtr.Zero)
        {
            try
            {
                AutomationElement? parent = TreeWalker.ControlViewWalker.GetParent(nameBox);
                if (parent is not null)
                {
                    combo = new IntPtr(parent.Current.NativeWindowHandle);
                }
            }
            catch (ElementNotAvailableException)
            {
                // The dialog changed under us; the box's own handle follows.
            }
        }

        if (combo != IntPtr.Zero)
        {
            IntPtr edit = FindWindowEx(combo, IntPtr.Zero, "Edit", null);
            if (edit != IntPtr.Zero)
            {
                return edit;
            }
        }

        return own != IntPtr.Zero
            ? own
            : throw new InvalidOperationException($"the file name box '{nameBox.Current.Name}' has no window");
    }

    /// <summary>The folder the dialog is showing, when its address bar exposes it.
    /// Best effort: an empty string means it could not be read.</summary>
    private static string DialogFolder(AutomationElement dialog)
    {
        try
        {
            foreach (AutomationElement edit in dialog.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)).Cast<AutomationElement>())
            {
                if (edit.Current.AutomationId is "1001" or "1148")
                {
                    continue;
                }

                if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern) &&
                    ((ValuePattern)pattern).Current.Value is { Length: > 0 } text &&
                    (text.Contains(@":\", StringComparison.Ordinal) || text.StartsWith(@"\\", StringComparison.Ordinal)))
                {
                    return text;
                }
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
            // The dialog moved on; the saved-file evidence names the folder.
        }

        return string.Empty;
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

    private static Dictionary<string, FileStamp> SnapshotFiles(IEnumerable<string> folders)
    {
        var files = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            foreach (string file in FilesOrNone(folder))
            {
                FileInfo info = new(file);
                files[file] = new FileStamp(info.Length, info.LastWriteTimeUtc);
            }
        }

        return files;
    }

    private static IEnumerable<string> FilesOrNone(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The timeout's evidence: any new or changed file in the folders a wrong
    /// save can land in, and the folder the dialog was showing.
    /// </summary>
    private static string WhereSaved(
        IReadOnlyDictionary<string, FileStamp> before,
        IReadOnlyList<string> folders,
        string shown)
    {
        var changed = new List<string>();
        foreach (string folder in folders)
        {
            foreach (string file in FilesOrNone(folder))
            {
                FileInfo info = new(file);
                if (!before.TryGetValue(file, out FileStamp mark) ||
                    mark.Length != info.Length ||
                    mark.LastWriteUtc != info.LastWriteTimeUtc)
                {
                    changed.Add($"'{file}' ({info.LastWriteTimeUtc:yyyy-MM-dd HH:mm:ss} UTC)");
                }
            }
        }

        string seen = shown.Length > 0 ? $" · the dialog was in '{shown}'" : string.Empty;
        return changed.Count > 0
            ? $"{seen} · it wrote: {string.Join("; ", changed.Take(8))}"
            : $"{seen} · no file was created or changed in {string.Join(", ", folders)}";
    }

    /// <summary>
    /// Commits the file name the way a user does: Enter in the name box, which
    /// the dialog's own message loop turns into its default button. Clicking
    /// Open or Save through UI Automation instead takes the list's selected
    /// item, not the text set through UI Automation, on this Windows build
    /// (measured 2026-11-28: Open picked the highlighted <c>id_ed25519.pub</c>),
    /// and a posted WM_COMMAND IDOK is ignored by the build VM's 26300. Enter
    /// commits the box on both.
    /// </summary>
    private static async Task CommitDialogAsync(AutomationElement nameBox)
    {
        nameBox.SetFocus();
        IntPtr hwnd = new(nameBox.Current.NativeWindowHandle);
        _ = PostMessage(hwnd, 0x0100, 0x0D, 0x001C0001); // WM_KEYDOWN VK_RETURN
        await Task.Delay(30);
        _ = PostMessage(hwnd, 0x0101, 0x0D, unchecked((nint)0xC01C0001)); // WM_KEYUP VK_RETURN
        await Task.Delay(30);
    }

    private const uint EmSelectAll = 0x00B1; // EM_SETSEL
    private const uint WmChar = 0x0102;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowName);

    /// <summary>The file name box: id 1001 in a Save dialog, 1148 in an Open dialog.</summary>
    private static async Task<AutomationElement> FileNameBoxAsync(AutomationElement dialog, string automationId)
    {
        AutomationElement? box = null;
        await WaitAsync(
            () => (box = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)))) is not null,
            TimeSpan.FromSeconds(10),
            "the file name box");
        return box!;
    }

    /// <summary>
    /// Answers the RDP control's certificate warning with Yes, as a user does.
    /// The "don't ask me again" box is never touched.
    /// </summary>
    public async Task AnswerRdpCertificateAsync(TimeSpan timeout)
    {
        AutomationElement dialog = await WaitDialogAsync(timeout);
        string text = DialogText(dialog);
        if (!text.Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"expected the RDP certificate dialog, got '{dialog.Current.Name}': {text}");
        }

        Click(DialogButton(dialog, "Yes"));
        await WaitAsync(() => Dialog() is null, TimeSpan.FromSeconds(10), "the certificate dialog to close");
    }

    /// <summary>
    /// Answers the tab's first-use tunnel-certificate question with Trust, and
    /// throws when the question on screen is not that one.
    /// </summary>
    public async Task TrustTunnelCertificateAsync(TimeSpan timeout)
    {
        await WaitAsync(() => IsShown("ConfirmCancelButton"), timeout, "the tunnel certificate question");
        string text = await WaitConfirmAsync();
        if (!text.Contains(" · trust it?", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"expected the tunnel certificate question: {text}");
        }

        ConfirmYes();
    }

    /// <summary>
    /// Answers the RDP control's certificate warning with Yes if one is already
    /// up, and returns true. Returns false at once when no such dialog is up,
    /// so a wait loop can keep working.
    /// </summary>
    public bool AnswerRdpCertificateIfShown()
    {
        if (Dialog() is not { } dialog ||
            !DialogText(dialog).Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Click(DialogButton(dialog, "Yes"));
        return true;
    }

    /// <summary>
    /// Presses Connect, answers a host-key prompt with Yes, and waits until the
    /// tab is connected or shows a new message.
    /// </summary>
    public async Task<string> PressConnectAsync(bool expectConnected = true, string target = "")
    {
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        try
        {
            string before = Text("MessageLine");
            Invoke("ConnectButton");
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(20))
            {
                // Only an ordinary first-connection prompt is accepted here. Any
                // other dialog (e.g. a new key type for a known host) is left for
                // the test to read and answer.
                if (Dialog() is { } dialog && DialogText(dialog).Contains("first connection to", StringComparison.Ordinal))
                {
                    Click(DialogButton(dialog, "Yes"));
                    HostKeyPrompts++;
                    await Task.Delay(200);
                    continue;
                }

                Query();
                AutomationElement[] hits =
                [
                    .. LiveWindow().FindAll(TreeScope.Descendants, new OrCondition(
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusLine"),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "MessageLine"),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "ConnectButton"))).Cast<AutomationElement>()
                ];
                AutomationElement? Line(string id) =>
                    hits.FirstOrDefault(element => element.Current.AutomationId == id);
                string status = Line("StatusLine")?.Current.Name ?? string.Empty;
                if (status.StartsWith("connected", StringComparison.Ordinal))
                {
                    await WaitAsync(() => Find("ConnectDialog") is null, TimeSpan.FromSeconds(10), "the connection dialog to close");
                    return status;
                }

                string message = Line("MessageLine")?.Current.Name ?? string.Empty;
                bool settled = Line("ConnectButton") is { Current.IsEnabled: true };
                if (!expectConnected && settled && message.Length > 0 &&
                    (message != before || watch.Elapsed > TimeSpan.FromSeconds(3)))
                {
                    return status;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"connect to {target} did not settle: status '{Text("StatusLine")}', message '{Text("MessageLine")}'");
        }
        finally
        {
            if (CountTime || WaitTrace.Path is not null)
            {
                long elapsed = (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                AddTime(ref _connectMs, ref _connectCount, elapsed);
                WaitTrace.Add("connect", elapsed, target.Length > 0 ? target : "connect");
            }
        }
    }

    public void Resize(double width, double height)
    {
        var transform = (TransformPattern)Window.GetCurrentPattern(TransformPattern.Pattern);
        transform.Resize(width, height);
    }

    /// <summary>
    /// Resizes the main window with SetWindowPos (pixels), which still works
    /// while a modal dialog, such as the RDP certificate question, makes UI
    /// Automation refuse <see cref="Resize"/>.
    /// </summary>
    public void ResizeWhileModal(int width, int height)
    {
        const uint NoMoveNoZOrderNoActivate = 0x0002 | 0x0004 | 0x0010;
        if (!SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, width, height, NoMoveNoZOrderNoActivate))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>Moves the main window with SetWindowPos (pixels), which works while the form's modal dialog disables it.</summary>
    public void Move(double x, double y)
    {
        const uint NoSizeNoZOrderNoActivate = 0x0001 | 0x0004 | 0x0010;
        if (!SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                (int)Math.Round(x),
                (int)Math.Round(y),
                0,
                0,
                NoSizeNoZOrderNoActivate))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    /// <summary>Where the machine's real pointer is, and the main window's rectangle, in screen pixels.</summary>
    public string RealPointerReport()
    {
        _ = GetWindowRect(MainWindowHandle, out ScreenRect window);
        string rect = $"window ({window.Left}, {window.Top}, {window.Right}, {window.Bottom})";
        return GetCursorPos(out CursorPoint point)
            ? $"real pointer ({point.X}, {point.Y}), {rect}"
            : $"real pointer unknown, {rect}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public ScreenRect Monitor;
        public ScreenRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(CursorPoint point, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>
    /// Moves the main window off the machine's real pointer; the pointer itself
    /// never moves. A posted hover cannot hold while the real pointer is over
    /// the window: opening the tip's popup makes Windows post a WM_MOUSEMOVE at
    /// the real pointer, which lands on another cell and clears the hover.
    /// What matters is that the real pointer is not over a terminal cell; off
    /// the whole window is the simple way to be sure of that.
    /// </summary>
    public void MoveOffRealPointer()
    {
        if (!GetCursorPos(out CursorPoint pointer) ||
            !GetWindowRect(MainWindowHandle, out ScreenRect window) ||
            pointer.X < window.Left || pointer.X >= window.Right ||
            pointer.Y < window.Top || pointer.Y >= window.Bottom)
        {
            return;
        }

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromPoint(pointer, MonitorDefaultToNearest), ref info))
        {
            throw new AssertFailedException($"cannot read the real pointer's monitor: {RealPointerReport()}");
        }

        int width = window.Right - window.Left;
        int height = window.Bottom - window.Top;
        int left = window.Left;
        int top = window.Top;
        bool fits = false;

        // A place that keeps the whole window on the work area first: a test
        // that hovers the bottom row needs it on screen, and below the pointer
        // it was 400 px past the screen's edge (focus 705).
        (int Left, int Top)[] whole =
        [
            (pointer.X - 16 - width, Math.Clamp(top, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height))),
            (pointer.X + 16, Math.Clamp(top, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height))),
            (Math.Clamp(left, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width)), pointer.Y - 16 - height),
            (Math.Clamp(left, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width)), pointer.Y + 16),
        ];
        foreach ((int candidateLeft, int candidateTop) in whole)
        {
            if (candidateLeft >= info.Work.Left && candidateTop >= info.Work.Top &&
                candidateLeft + width <= info.Work.Right && candidateTop + height <= info.Work.Bottom)
            {
                left = candidateLeft;
                top = candidateTop;
                fits = true;
                break;
            }
        }

        // Else right of the pointer, then below it; both keep the window's
        // top-left corner (where the tests' text is) on the work area.
        int rightLeft = pointer.X + 16;
        if (fits)
        {
            // Placed above.
        }
        else if (KeepsOnScreen(rightLeft, top, width, height, info.Work))
        {
            left = rightLeft;
            fits = true;
        }
        else
        {
            int belowTop = pointer.Y + 16;
            if (KeepsOnScreen(left, belowTop, width, height, info.Work))
            {
                top = belowTop;
                fits = true;
            }
        }

        if (!fits)
        {
            throw new AssertFailedException($"no room to move the window off the real pointer: {RealPointerReport()}");
        }

        Move(left, top);

        if (GetWindowRect(MainWindowHandle, out ScreenRect moved) &&
            pointer.X >= moved.Left && pointer.X < moved.Right &&
            pointer.Y >= moved.Top && pointer.Y < moved.Bottom)
        {
            throw new AssertFailedException($"the window is still under the real pointer: {RealPointerReport()}");
        }
    }

    /// <summary>True when 640 × 420 of the window at (left, top) stays on the work area.</summary>
    private static bool KeepsOnScreen(int left, int top, int width, int height, ScreenRect work) =>
        left >= work.Left && top >= work.Top &&
        Math.Min(left + width, work.Right) - left >= 640 &&
        Math.Min(top + height, work.Bottom) - top >= 420;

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

    /// <summary>Bring the app window forward without any OS input (attaching to the foreground thread when the lock refuses).</summary>
    public void BringToFront()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            _ = SetForegroundWindow(_hwnd);
            if (GetForegroundWindow() == _hwnd)
            {
                return;
            }

            Thread.Sleep(25);
        }

        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        uint targetThread = GetWindowThreadProcessId(_hwnd, out _);
        uint current = GetCurrentThreadId();
        bool attachedForeground = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != current && targetThread != foregroundThread && AttachThreadInput(current, targetThread, true);
        try
        {
            _ = ShowWindow(_hwnd, 9 /* SW_RESTORE */);
            _ = BringWindowToTop(_hwnd);
            _ = SetForegroundWindow(_hwnd);
            _ = SetFocus(_hwnd);
        }
        finally
        {
            if (attachedTarget)
            {
                _ = AttachThreadInput(current, targetThread, false);
            }

            if (attachedForeground)
            {
                _ = AttachThreadInput(current, foregroundThread, false);
            }
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisibleNative(IntPtr hwnd);

    public static bool IsWindowVisible(IntPtr hwnd) => IsWindowVisibleNative(hwnd);

    /// <summary>Escape goes to the window with the keyboard focus, a popup included.</summary>
    public IntPtr LastPostedWindow { get; private set; }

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

    public Task EscapeAsync()
    {
        IntPtr hwnd = FocusedHwnd();
        if (hwnd == IntPtr.Zero)
        {
            hwnd = _hwnd;
        }

        LastPostedWindow = hwnd;
        return EscapeWindowAsync(hwnd);
    }

    /// <summary>Escape posted to one specific window (a menu popup, whose focus the desktop may not report).</summary>
    public static Task EscapeWindowAsync(IntPtr hwnd)
    {
        _ = PostMessage(hwnd, 0x100, 0x1B, 0x00010001);
        _ = PostMessage(hwnd, 0x101, 0x1B, unchecked((nint)0xC0010001));
        return Task.Delay(30);
    }

    /// <summary>Ends the active tab's session the way a user does: `exit` in the shell, then the ended tab's links.</summary>
    public async Task ExitAsync()
    {
        Term term = await ActiveTerminalAsync();
        await term.RunAsync("exit");
        await WaitAsync(() => IsShown("StatusReconnect"), TimeSpan.FromSeconds(10), "the ended tab's Reconnect");
    }

    /// <summary>
    /// The app's visible top-level windows: the main window and every popup
    /// (the drawer, a card, a sheet, an open drop-down or context menu).
    /// </summary>
    public IntPtr[] TopLevelWindows()
    {
        uint mine = (uint)_process.Id;
        var visible = new List<IntPtr>();
        _ = EnumWindows(
            (hwnd, unused) =>
            {
                _ = GetWindowThreadProcessId(hwnd, out uint process);
                if (process == mine && IsWindowVisibleNative(hwnd))
                {
                    visible.Add(hwnd);
                }

                return true;
            },
            IntPtr.Zero);
        IntPtr[] apps = [.. visible.Where(hwnd => WindowNumber(hwnd) > 0)];
        if (apps.Length <= 1)
        {
            return [.. visible];
        }

        // With several app windows, another window and its popups (the root
        // owner chain's end is that window) are not this driver's.
        var found = new List<IntPtr>();
        foreach (IntPtr hwnd in visible)
        {
            if (hwnd != _hwnd && WindowNumber(hwnd) > 0)
            {
                continue;
            }

            IntPtr owner = hwnd;
            for (int guard = 0; guard < 32; guard++)
            {
                IntPtr next = GetWindow(owner, GwOwner);
                if (next == IntPtr.Zero)
                {
                    break;
                }

                owner = next;
            }

            if (owner != IntPtr.Zero && owner != _hwnd && WindowNumber(owner) > 0)
            {
                continue;
            }

            found.Add(hwnd);
        }

        return [.. found];
    }

    /// <summary>
    /// A press and release posted to <paramref name="hwnd"/> at
    /// <paramref name="element"/>'s centre (no OS input). WPF may ignore the
    /// press itself; the app's own message filters still see it.
    /// </summary>
    public static async Task PostClickAsync(IntPtr hwnd, AutomationElement element)
    {
        Rect bounds = element.Current.BoundingRectangle;
        var point = new NativePoint
        {
            X = (int)Math.Round(bounds.X + (bounds.Width / 2)),
            Y = (int)Math.Round(bounds.Y + (bounds.Height / 2)),
        };
        if (!ScreenToClient(hwnd, ref point))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // A real click follows a move; WPF's input provider hit-tests from it.
        _ = PostMessage(hwnd, WmMouseMove, 0, Point(point.X, point.Y));
        await Task.Delay(15);
        _ = PostMessage(hwnd, WmLButtonDown, MkLButton, Point(point.X, point.Y));
        await Task.Delay(30);
        _ = PostMessage(hwnd, WmLButtonUp, 0, Point(point.X, point.Y));
        await Task.Delay(400);
    }

    /// <summary>
    /// Whether the app's UI thread has taken every message posted to it before
    /// this call (a posted press, say) through its message filters, within
    /// <paramref name="timeout"/>. A marker posted to the main window after
    /// them is written to the key trace by the app's thread filter
    /// (MainWindow.TraceKeys); one thread's posted messages are taken in the
    /// order they were posted, whichever of its windows they are for, so the
    /// marker's line proves that the overlay's filter saw the earlier press,
    /// whether or not WPF acted on it (vetting L-8).
    /// </summary>
    public async Task<bool> PostedMessagesTakenAsync(TimeSpan timeout)
    {
        long marker = Interlocked.Increment(ref _chordMarker);
        if (!PostMessage(MainWindowHandle, ChordMarkerMessage, (nint)marker, 0))
        {
            throw new InvalidOperationException($"the marker could not be posted to the main window 0x{MainWindowHandle:X}");
        }

        string needle = $"chord-marker {marker}";
        var watch = Stopwatch.StartNew();
        while (!TraceContains(needle))
        {
            if (watch.Elapsed >= timeout)
            {
                return false;
            }

            await Task.Delay(20);
        }

        return true;
    }

    /// <summary>
    /// True while this terminal-services session is locked (or its input
    /// desktop is otherwise not this session's): Windows then drops posted
    /// mouse input, as the WSL machine's locked remote session does
    /// (2026-11-27). <c>GetCursorPos</c> alone is not enough there: it still
    /// answers in a locked session, so the session's own lock flag is asked
    /// first and the cursor is the fallback.
    /// </summary>
    public static bool DesktopIsLocked()
    {
        if (WTSQuerySessionInformation(IntPtr.Zero, -1, WTSSessionInfoEx, out IntPtr buffer, out _))
        {
            try
            {
                // WTSINFOEXW: Level (4), then the 8-byte-aligned WTSINFOEX_LEVEL1:
                // 4 bytes of padding, SessionId (offset 8), SessionState (12),
                // SessionFlags (16). Offset 12 is the connect state, where 0 is
                // WTSActive: reading it called every active session locked
                // (measured 2026-11-28 on an unlocked console: 12 = 0, 16 = 1).
                // WTS_SESSIONSTATE_LOCK is 0 and WTS_SESSIONSTATE_UNLOCK is 1.
                return Marshal.ReadInt32(buffer, 16) == 0;
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        return !GetCursorPos(out _);
    }

    private const int WTSSessionInfoEx = 25;

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pointer);

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    /// <summary>The window of the app's UI thread that has keyboard focus: where real typing goes.</summary>
    public IntPtr FocusedHwnd()
    {
        uint thread = GetWindowThreadProcessId(_hwnd, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref info) ? info.Focus : IntPtr.Zero;
    }

    /// <summary>
    /// Types like a keyboard: characters, then Enter, posted to whichever
    /// window has keyboard focus (no OS input).
    /// </summary>
    public async Task TypeIntoFocusAsync(string text, bool enter)
    {
        IntPtr hwnd = FocusedHwnd();
        foreach (char c in text)
        {
            _ = PostMessage(hwnd, 0x102, c, 1); // WM_CHAR
        }

        if (enter)
        {
            _ = PostMessage(hwnd, 0x100, 0x0D, 0x001C0001); // WM_KEYDOWN VK_RETURN
            _ = PostMessage(hwnd, 0x102, '\r', 0x001C0001);
            _ = PostMessage(hwnd, 0x101, 0x0D, unchecked((nint)0xC01C0001));
        }

        await Task.Delay(150);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public int CaretLeft;
        public int CaretTop;
        public int CaretRight;
        public int CaretBottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);

    /// <summary>A key press for the window with the keyboard focus, a popup included.</summary>
    public Task KeyAsync(int virtualKey)
    {
        IntPtr hwnd = FocusedHwnd();
        if (hwnd == IntPtr.Zero)
        {
            hwnd = _hwnd;
        }

        nint down = (nint)(0x00000001 | ((long)virtualKey << 16));
        nint up = (nint)(0xC0000001L | ((long)virtualKey << 16));
        LastPostedWindow = hwnd;
        _ = PostMessage(hwnd, 0x100, virtualKey, down);
        _ = PostMessage(hwnd, 0x101, virtualKey, up);
        AddTime(ref AppDriver._inputDelayMs, ref AppDriver._inputDelayCount, 30);
        return Task.Delay(30);
    }

    // The W entry point, so no posted WM_CHAR goes through the ANSI code page
    // (see Term.PostMessage).
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);

    /// <summary>
    /// Presses a chord without OS input: one dedicated thread attaches to the
    /// app's UI thread, sets the modifiers, posts the key, and keeps them set
    /// until <paramref name="until"/> says the app handled it (then resets and
    /// detaches). All of that runs on that thread: an <c>await</c> between the
    /// calls can resume on another pool thread, where the keyboard state and
    /// the attachment do not exist. The evidence is kept in
    /// <see cref="LastChordDiagnostics"/> for a timeout.
    /// <paramref name="keyUpAfterChar"/> posts the key's key-up only after the
    /// app has handled its key-down, so the character that key-down made
    /// reaches the window first, as with a real keyboard.
    /// </summary>
    public Task ChordAsync(
        int virtualKey,
        bool ctrl = false,
        bool shift = false,
        bool alt = false,
        Func<bool>? until = null,
        TimeSpan? timeout = null,
        bool keyUpAfterChar = false)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(10);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                ChordOnOneThread(virtualKey, ctrl, shift, alt, until ?? (() => true), limit, keyUpAfterChar);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "acceptance chord",
        };
        thread.Start();
        if (!thread.Join(limit + TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException($"the chord thread did not finish; chord evidence: {LastChordDiagnostics}");
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return Task.CompletedTask;
    }

    private void ChordOnOneThread(
        int virtualKey,
        bool ctrl,
        bool shift,
        bool alt,
        Func<bool> until,
        TimeSpan timeout,
        bool keyUpAfterChar)
    {
        IntPtr main = _hwnd;
        uint appThread = GetWindowThreadProcessId(main, out _);
        uint chordThread = GetCurrentThreadId();
        uint attachThread = chordThread;
        uint setThread = chordThread;
        uint readThread = chordThread;
        uint postThread = chordThread;
        uint resetThread = chordThread;
        uint detachThread = chordThread;
        bool attached = false;
        bool stateSet = false;
        var evidence = new System.Text.StringBuilder();
        try
        {
            if (appThread != chordThread)
            {
                attachThread = GetCurrentThreadId();
                attached = AttachThreadInput(chordThread, appThread, true);
            }

            byte[] state = new byte[256];
            if (ctrl)
            {
                state[0x11] = 0x80;
                state[0xA2] = 0x80;
            }

            if (shift)
            {
                state[0x10] = 0x80;
                state[0xA0] = 0x80;
            }

            if (alt)
            {
                state[0x12] = 0x80;
                state[0xA4] = 0x80;
            }

            setThread = GetCurrentThreadId();
            stateSet = SetKeyboardState(state);
            readThread = GetCurrentThreadId();
            byte[] readBack = new byte[256];
            _ = GetKeyboardState(readBack);
            IntPtr target = GetFocus();
            if (target == IntPtr.Zero)
            {
                target = main;
            }

            evidence.Append(CultureInfo.InvariantCulture,
                $"testThread={chordThread} appThread={appThread} attach={attached} setState={stateSet} ");
            evidence.Append(CultureInfo.InvariantCulture,
                $"state ctrl={(readBack[0x11] & 0x80) != 0} shift={(readBack[0x10] & 0x80) != 0} alt={(readBack[0x12] & 0x80) != 0} ");
            evidence.Append(CultureInfo.InvariantCulture, $"target=0x{target:X} '{WindowClass(target)}' ");

            // The app's thread filter sees the chord before WPF's input manager
            // has updated its modifier state. Posting the modifiers to the same
            // window first makes that state current when the chord key arrives.
            bool ctrlKey = ctrl && virtualKey != 0x11;
            bool shiftKey = shift && virtualKey != 0x10;
            bool altKey = alt && virtualKey != 0x12;
            if (ctrlKey)
            {
                PostVirtualKey(target, 0x11, up: false);
            }

            if (shiftKey)
            {
                PostVirtualKey(target, 0x10, up: false);
            }

            if (altKey)
            {
                PostVirtualKey(target, 0x12, up: false);
            }

            // With Alt down, Windows sends the key as a system key
            // (WM_SYSKEYDOWN/UP, context bit 29 set), which WPF reports as
            // Key.System; a plain WM_KEYDOWN would pass a test the real
            // keyboard fails (the drawer's Alt+Up, 2026-12-03).
            nint scan = (nint)MapVirtualKey((uint)virtualKey, 0);
            nint context = altKey ? (nint)(1L << 29) : 0;
            nint down = (nint)(1 | (scan << 16)) | context;
            nint up = (nint)(1 | (scan << 16) | 0xC0000000L) | context;
            long beforeTrace = TraceLength();
            postThread = GetCurrentThreadId();
            _ = PostMessage(target, altKey ? 0x104u : 0x100u, virtualKey, down);
            if (keyUpAfterChar)
            {
                // Posted back to back, the key-up is queued before the
                // WM_CHAR that TranslateMessage posts while the key-down is
                // handled, so the window sees the key-up first; a real keyboard
                // never does that, and a terminal forwarding every key event
                // (ConPTY's win32-input-mode) then loses Ctrl+C. A marker after
                // the key-down is taken only after the key-down was handled,
                // so the key-up posted once its trace line is written comes
                // after the character.
                long keyDownMarker = Interlocked.Increment(ref _chordMarker);
                _ = PostMessage(target, ChordMarkerMessage, (nint)keyDownMarker, 0);
                WaitForChordMarker(keyDownMarker, timeout, "the chord's key-down");
                evidence.Append(CultureInfo.InvariantCulture, $"key-down-marker={keyDownMarker} ");
            }

            _ = PostMessage(target, altKey ? 0x105u : 0x101u, virtualKey, up);

            var watch = Stopwatch.StartNew();
            while (!Handled(until))
            {
                if (watch.Elapsed >= timeout)
                {
                    throw new TimeoutException(
                        $"timed out after {timeout.TotalSeconds:0} s waiting for the chord to be handled; " +
                        $"key trace +{TraceLength() - beforeTrace} bytes, {KeySeen(virtualKey)}; chord evidence: {evidence}");
                }

                Thread.Sleep(20);
            }

            if (altKey)
            {
                PostVirtualKey(target, 0x12, up: true);
            }

            if (shiftKey)
            {
                PostVirtualKey(target, 0x10, up: true);
            }

            if (ctrlKey)
            {
                PostVirtualKey(target, 0x11, up: true);
            }

            // The marker is queued after the chord key and every modifier
            // key-up. Its trace line proves the app drained them; the
            // synchronous no-op then waits for the handler that logged it.
            long marker = Interlocked.Increment(ref _chordMarker);
            _ = PostMessage(target, ChordMarkerMessage, (nint)marker, 0);
            WaitForChordMarker(marker, timeout);
            // To the same window: the terminal window's thread has then handled
            // the key-ups too, not only the app's filter.
            _ = SendMessageTimeout(target, 0, 0, 0, SmtoBlock | SmtoAbortIfHung, 5_000, out _);

            evidence.Append(CultureInfo.InvariantCulture,
                $"key=0x{virtualKey:X2} handled-in={watch.ElapsedMilliseconds}ms marker={marker} {KeySeen(virtualKey)}");
        }
        finally
        {
            resetThread = GetCurrentThreadId();
            _ = SetKeyboardState(new byte[256]);
            if (attached)
            {
                detachThread = GetCurrentThreadId();
                _ = AttachThreadInput(chordThread, appThread, false);
            }

            evidence.Append(CultureInfo.InvariantCulture,
                $" threads attach={attachThread} set={setThread} read={readThread} post={postThread} reset={resetThread} detach={detachThread}");
            LastChordDiagnostics = evidence.ToString();
        }
    }

    /// <summary>A condition read while the chord holds its modifiers; a tree that changed under it is asked again.</summary>
    private static bool Handled(Func<bool> until)
    {
        try
        {
            return until();
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static void PostVirtualKey(IntPtr hwnd, int virtualKey, bool up)
    {
        nint scan = (nint)MapVirtualKey((uint)virtualKey, 0);
        nint key = up
            ? (nint)(1 | (scan << 16) | 0xC0000000L)
            : (nint)(1 | (scan << 16));
        _ = PostMessage(hwnd, up ? 0x101u : 0x100u, virtualKey, key);
    }

    /// <summary>The byte length of the app's key trace; the app appends one line per key-down.</summary>
    private long TraceLength()
    {
        try
        {
            return File.Exists(KeyTracePath) ? new FileInfo(KeyTracePath).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>Waits for the app's marker line, queued after the chord key and every modifier key-up.</summary>
    private void WaitForChordMarker(long marker, TimeSpan timeout, string drained = "the chord's key-ups")
    {
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        bool timedOut = false;
        try
        {
            var watch = Stopwatch.StartNew();
            string needle = $"chord-marker {marker}";
            while (!TraceContains(needle))
            {
                if (watch.Elapsed >= timeout)
                {
                    throw new TimeoutException(
                        $"the app did not drain {drained} within {timeout.TotalSeconds:0} s (marker {marker}); key trace: {KeyTracePath}");
                }

                Thread.Sleep(5);
            }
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
                WaitTrace.Add(
                    "chord",
                    (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds,
                    $"marker {marker}",
                    timedOut);
            }
        }
    }

    private bool TraceContains(string text)
    {
        try
        {
            if (!File.Exists(KeyTracePath))
            {
                return false;
            }

            using var stream = new FileStream(KeyTracePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Contains(text, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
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

    /// <summary>What the last chord saw: threads, attach/state results, focus, and whether its key reached the app.</summary>
    public string LastChordDiagnostics { get; private set; } = "no chord yet";

    private string KeySeen(int virtualKey)
    {
        string path = KeyTracePath;
        try
        {
            if (!File.Exists(path))
            {
                return "key not seen by the app";
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Contains($"key=0x{virtualKey:X2}", StringComparison.OrdinalIgnoreCase)
                ? "key reached the app"
                : "key not seen by the app";
        }
        catch (IOException)
        {
            return "key trace unreadable";
        }
    }

    /// <summary>
    /// Holds modifiers for a gesture, on one dedicated thread: attach, set the
    /// state, run <paramref name="whileHeld"/> there, then wait until
    /// <paramref name="until"/> proves the app handled the gesture. Only then
    /// reset and detach, on that same thread.
    /// </summary>
    public Task HoldModifiersAsync(
        Action whileHeld,
        Func<bool>? until = null,
        bool ctrl = false,
        bool shift = false,
        bool alt = false,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(whileHeld);
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(10);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                HoldOnOneThread(whileHeld, until ?? (() => true), ctrl, shift, alt, limit);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "acceptance held modifiers",
        };
        thread.Start();
        if (!thread.Join(limit + TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("the held-modifiers thread did not finish");
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return Task.CompletedTask;
    }

    private void HoldOnOneThread(
        Action whileHeld,
        Func<bool> until,
        bool ctrl,
        bool shift,
        bool alt,
        TimeSpan timeout)
    {
        IntPtr hwnd = _hwnd;
        uint appThread = GetWindowThreadProcessId(hwnd, out _);
        uint holdThread = GetCurrentThreadId();
        bool attached = false;
        bool stateSet = false;
        try
        {
            if (appThread != holdThread)
            {
                attached = AttachThreadInput(holdThread, appThread, true);
            }

            byte[] state = new byte[256];
            if (ctrl)
            {
                state[0x11] = 0x80;
                state[0xA2] = 0x80;
            }

            if (shift)
            {
                state[0x10] = 0x80;
                state[0xA0] = 0x80;
            }

            if (alt)
            {
                state[0x12] = 0x80;
                state[0xA4] = 0x80;
            }

            stateSet = SetKeyboardState(state);
            whileHeld();
            var watch = Stopwatch.StartNew();
            while (!Handled(until))
            {
                if (watch.Elapsed >= timeout)
                {
                    throw new TimeoutException(
                        $"timed out after {timeout.TotalSeconds:0} s holding the modifiers; stateSet={stateSet}");
                }

                Thread.Sleep(20);
            }
        }
        finally
        {
            _ = SetKeyboardState(new byte[256]);
            if (attached)
            {
                _ = AttachThreadInput(holdThread, appThread, false);
            }
        }
    }

    public bool ModifiersClear()
    {
        IntPtr hwnd = _hwnd;
        uint appThread = GetWindowThreadProcessId(hwnd, out _);
        uint testThread = GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (appThread != testThread)
            {
                attached = AttachThreadInput(testThread, appThread, true);
            }

            byte[] state = new byte[256];
            _ = GetKeyboardState(state);
            return (state[0x10] & 0x80) == 0 && (state[0x11] & 0x80) == 0 && (state[0x12] & 0x80) == 0;
        }
        finally
        {
            if (attached)
            {
                _ = AttachThreadInput(testThread, appThread, false);
            }
        }
    }
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachFlag);

    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;

    /// <summary>A no-op message the app traces; it is queued after the chord's last key-up.</summary>
    private const uint ChordMarkerMessage = 0x8001;

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hwnd,
        uint message,
        nint wParam,
        nint lParam,
        uint flags,
        uint timeout,
        out nint result);

    private const uint WmMouseMove = 0x200;
    private const uint WmLButtonDown = 0x201;
    private const uint WmLButtonUp = 0x202;
    private const int MkLButton = 1;

    private static nint Point(double x, double y) => (nint)((((int)y & 0xFFFF) << 16) | ((int)x & 0xFFFF));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    // ----------------------------------------------------------- terminal

    private static readonly PropertyCondition TerminalCondition = new(AutomationElement.ClassNameProperty, "WPFTermControl");
    private static readonly PropertyCondition TerminalCardCondition = new(AutomationElement.AutomationIdProperty, "TerminalCard");

    /// <summary>The terminal of the visible tab.</summary>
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

    /// <summary>
    /// The active terminal once it is no longer <paramref name="previous"/>: a
    /// tab switch can be reported before its native terminal has the focus, so
    /// a read straight after a pill click can still be the old tab (vetting
    /// L-2/L-12). The arrival wait is 15 s; a desktop that never switches (a
    /// stuck app) fails loudly.
    /// </summary>
    public async Task<Term> ActiveTerminalAfterAsync(IntPtr previous)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            Term term = await ActiveTerminalAsync();
            if (term.Hwnd != previous)
            {
                return term;
            }

            if (watch.Elapsed >= TimeSpan.FromSeconds(15))
            {
                throw new TimeoutException($"the active terminal did not change from 0x{previous:X}");
            }

            await Task.Delay(50);
        }
    }

    public async Task<Term> ActiveTerminalAsync()    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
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
            }
            catch (ElementNotAvailableException)
            {
                // The tree changed under us; ask again.
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("no visible terminal");
    }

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

    /// <summary>
    /// Waits for a question in the header bar (the app's own prompt, not a
    /// system dialog) and returns its text. Cancel must be the default, and
    /// Close for a tab's `close {title}?` (PLAN.md 7); when it does not get the keyboard, the failure says where the
    /// keyboard is, and <paramref name="step"/> which wait it was.
    /// </summary>
    public async Task<string> WaitConfirmAsync(string? step = null)
    {
        await WaitAsync(() => IsShown("ConfirmCancelButton"), TimeSpan.FromSeconds(10), "the question in the header");
        try
        {
            string text = Text("ConfirmText");
            string button = text.StartsWith("close ", StringComparison.Ordinal) ? "ConfirmYesButton" : "ConfirmCancelButton";
            await WaitAsync(() => Get(button).Current.HasKeyboardFocus, TimeSpan.FromSeconds(5), $"{button} as the default for '{text}'");
        }
        catch (TimeoutException ex)
        {
            string where = step is null ? string.Empty : $" at: {step}";
            throw new AssertFailedException($"{ex.Message}{where}{Environment.NewLine}{KeyboardReport()}");
        }

        if (Dialog() is not null)
        {
            throw new InvalidOperationException("a system dialog appeared instead of the header question");
        }

        return Text("ConfirmText");
    }

    /// <summary>
    /// Where the keyboard was when a question's Cancel did not get it: the
    /// focused element, the foreground window, the Cancel button's state and
    /// the question's text, one line each. A read that fails says so on its
    /// own line, so this report never replaces the failure it explains.
    /// </summary>
    private string KeyboardReport()
    {
        string[] lines =
        [
            ReadLine("focused element", () =>
            {
                AutomationElement? element = AutomationElement.FocusedElement;
                if (element is null)
                {
                    return "none";
                }

                AutomationElement.AutomationElementInformation current = element.Current;
                return $"{current.ControlType.ProgrammaticName} AutomationId='{current.AutomationId}' " +
                    $"Name='{current.Name}' (pid {current.ProcessId}: {ProcessName(current.ProcessId)})";
            }),
            ReadLine("foreground window", () =>
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero)
                {
                    return "none";
                }

                _ = GetWindowThreadProcessId(hwnd, out uint processId);
                // GetWindowText is empty for another process's window, which is
                // exactly the case this line exists for (a system warning, a
                // console): its class is what still tells them apart.
                string title = WindowTitle(hwnd);
                string window = title.Length > 0 ? $"'{title}'" : $"(no title) class '{WindowClass(hwnd)}'";
                return $"{window} (0x{hwnd:X}, pid {processId}: {ProcessName((int)processId)})";
            }),
            ReadLine("ConfirmCancelButton", () =>
            {
                AutomationElement button = Get("ConfirmCancelButton");
                return $"enabled={button.Current.IsEnabled} keyboardFocusable={button.Current.IsKeyboardFocusable}";
            }),
            ReadLine("ConfirmText", () => $"'{Get("ConfirmText").Current.Name}'"),
        ];

        return string.Join(Environment.NewLine, lines);
    }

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

    public void ConfirmYes() => Invoke("ConfirmYesButton");

    public void ConfirmCancel() => Invoke("ConfirmCancelButton");

    /// <summary>The drawer is up: the saved sessions are reachable.</summary>
    public async Task ShowDrawerAsync()
    {
        // The form's dialog is modal: a test that wants the drawer dismisses it
        // the way a person would, with the form's Cancel.
        if (Find("ConnectDialog") is not null)
        {
            Invoke("CancelDialogButton");
            await WaitAsync(() => Find("ConnectDialog") is null, TimeSpan.FromSeconds(10), "the dialog closed for the drawer");
        }

        await WaitAsync(() => Find("DrawerButton") is not null, TimeSpan.FromSeconds(10), "the drawer button");
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (!IsShown("SessionDrawer"))
            {
                Invoke("DrawerButton");
            }

            try
            {
                await WaitAsync(() => IsShown("SessionDrawer"), TimeSpan.FromSeconds(2), "the session drawer");
                return;
            }
            catch (TimeoutException) when (attempt < 3)
            {
                await Task.Delay(200);
            }
        }

        throw new TimeoutException(
            $"the session drawer did not stay open; last overlay close: {LastOverlayCloseReason()}");
    }

    /// <summary>
    /// Why the app last closed a drawer, card or sheet, as the app records it
    /// on the drawer button's HelpText; <c>none</c> when it has not closed one.
    /// </summary>
    public string LastOverlayCloseReason()
    {
        string reason = Find("DrawerButton")?.Current.HelpText ?? string.Empty;
        return reason.Length > 0 ? reason : "none";
    }

    /// <summary>Escape closes the drawer, as it does for the user; a drawer that is not open is left alone.</summary>
    public async Task HideDrawerAsync()
    {
        if (!IsShown("SessionDrawer"))
        {
            return;
        }

        await EscapeAsync();
        await WaitAsync(() => !IsShown("SessionDrawer"), TimeSpan.FromSeconds(10), "the drawer to close");
    }

    /// <summary>A session row of the drawer, by the session's name.</summary>
    public AutomationElement? DrawerSessionRow(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerSession"),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    /// <summary>A saved layout's row in the drawer, by the layout's name.</summary>
    public AutomationElement? DrawerLayoutRow(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerLayoutRow"),
        new PropertyCondition(AutomationElement.NameProperty, $"{name} layout")));

    /// <summary>The drawer, a layout row's menu and one of its items (PLAN.md 4.5).</summary>
    public async Task DrawerLayoutMenuAsync(string name, string item)
    {
        await ShowDrawerAsync();
        AutomationElement row = DrawerLayoutRow(name)
            ?? throw new InvalidOperationException($"layout {name} not found in the drawer");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>≡ → Save Layout…, then the name typed into the field and Enter.</summary>
    public async Task SaveLayoutAsync(string name)
    {
        Invoke("TabMenuButton");
        Click(await WaitMenuItemAsync("Save Layout…", TimeSpan.FromSeconds(5)));
        await WaitAsync(() => IsShown("DrawerLayoutNameField"), TimeSpan.FromSeconds(10), "the layout name field");
        await WaitFocusAsync("DrawerLayoutNameField", "the layout name field's focus");
        await TypeIntoFocusAsync(name, enter: true);
    }

    /// <summary>A folder row of the drawer, by the folder's name.</summary>
    public AutomationElement? DrawerFolderRow(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolder"),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    /// <summary>The drawer's rows, in order: folder headers are rows too.</summary>
    public AutomationElement[] DrawerRows()
    {
        AutomationElement? tree = Find("DrawerTree");
        return tree is null
            ? []
            : [.. tree.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>()];
    }

    /// <summary>Text inside a drawer row, e.g. "home 2" or "nas ⚡".</summary>
    public static string RowText(AutomationElement row) => string.Join(
        ' ',
        row.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(element => element.Current.Name)
            .Where(name => name.Length > 0));

    /// <summary>The drawer's ⋯ menu, then one of its items (New Folder, Import…, Export…, Settings).</summary>
    public async Task DrawerMoreAsync(string item)
    {
        await OpenDrawerMoreAsync();
        Invoke(item);
    }

    /// <summary>The drawer's ⋯ menu, open, its Settings item showing.</summary>
    public async Task OpenDrawerMoreAsync()
    {
        Invoke("DrawerMore");
        await WaitAsync(() => IsShown("DrawerSettings"), TimeSpan.FromSeconds(5), "the drawer's ⋯ menu");
    }

    /// <summary>The drawer's ⋯ → Settings: the settings card.</summary>
    public async Task OpenSettingsAsync()
    {
        await ShowDrawerAsync();
        await DrawerMoreAsync("DrawerSettings");
        try
        {
            await WaitAsync(() => IsShown("SettingsCard"), TimeSpan.FromSeconds(10), "the settings card");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; last overlay close: {LastOverlayCloseReason()}", ex);
        }
    }

    /// <summary>The drawer's Import…: the import sheet.</summary>
    public async Task OpenImportAsync()
    {
        await ShowDrawerAsync();
        await DrawerMoreAsync("DrawerImport");
        await WaitAsync(() => IsShown("ImportSheet"), TimeSpan.FromSeconds(10), "the import sheet");
    }

    /// <summary>The drawer's Export…: the export sheet.</summary>
    public async Task OpenExportAsync()
    {
        await ShowDrawerAsync();
        await DrawerMoreAsync("DrawerExport");
        await WaitAsync(() => IsShown("ExportSheet"), TimeSpan.FromSeconds(10), "the export sheet");
    }
    /// <summary>The rename field inside a folder row, while that row is renamed.</summary>
    public AutomationElement? DrawerFolderRenameField(string folder) => DrawerFolderRow(folder)?.FindFirst(
        TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderRenameField"));

    /// <summary>The drawer, a folder row's menu and one of its items.</summary>
    public async Task DrawerFolderMenuAsync(string folder, string item)
    {
        await ShowDrawerAsync();
        AutomationElement row = DrawerFolderRow(folder)
            ?? throw new InvalidOperationException($"folder {folder} not found in the drawer");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>The drawer, a session's Move to and one of its folders (`no folder` for none).</summary>
    public async Task MoveSavedToAsync(string name, string folder)
    {
        await ShowDrawerAsync();
        AutomationElement row = DrawerSessionRow(name)
            ?? throw new InvalidOperationException($"saved session {name} not found in the drawer");
        await OpenContextMenuAsync(row);
        Expand(await WaitMenuItemAsync("Move to", TimeSpan.FromSeconds(5)));
        Click(await WaitMenuItemAsync(folder, TimeSpan.FromSeconds(5)));
    }
    /// <summary>The drawer, the session's row menu and one of its items.</summary>
    public async Task DrawerMenuAsync(string name, string item)
    {
        await ShowDrawerAsync();
        AutomationElement row = DrawerSessionRow(name)
            ?? throw new InvalidOperationException($"saved session {name} not found in the drawer");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>The drawer, the launch card's menu (its right-click) and one of its items (PLAN.md 3.15).</summary>
    public async Task DrawerLocalMenuAsync(string item)
    {
        await ShowDrawerAsync();
        AutomationElement row = Find("DrawerLaunch")
            ?? throw new InvalidOperationException("the launch card is not in the drawer");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>Opens a saved session: the drawer, the row menu, Open.</summary>
    public Task OpenSavedAsync(string name) => DrawerMenuAsync(name, "Open");

    /// <summary>Opens a saved session in a new tab: the drawer, the row menu, Open in New Tab.</summary>
    public Task OpenSavedInNewTabAsync(string name) => DrawerMenuAsync(name, "Open in New Tab");

    /// <summary>Edits a saved session in the form: the drawer, the row menu, Edit, then the form.</summary>
    public async Task EditSavedAsync(string name)
    {
        await DrawerMenuAsync(name, "Edit");
        await WaitAsync(
            () => Find("FormName") is { } field &&
                ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == name,
            TimeSpan.FromSeconds(10),
            $"the form to hold {name}");
    }

    /// <summary>Waits for a session in sessions.json (or for it to be gone), without any UI.</summary>
    public Task WaitSavedAsync(string name, bool present = true) =>
        WaitAsync(
            () =>
            {
                if (!File.Exists(SessionsPath))
                {
                    return !present;
                }

                try
                {
                    // Shared for everything, delete included: a poll that held
                    // the file would make the app's own replace fail.
                    using var stream = new FileStream(SessionsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var document = System.Text.Json.JsonDocument.Parse(stream);
                    bool found = document.RootElement.GetProperty("sessions").EnumerateArray().Any(
                        session => session.TryGetProperty("name", out System.Text.Json.JsonElement value) &&
                                   value.GetString() == name);
                    return found == present;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or KeyNotFoundException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(10),
            present ? $"{name} to be saved" : $"{name} to be gone");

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
            int[] delays = [15, 25, 40, 60, 100, 150, 250];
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

    /// <summary>The capture as an image, alpha kept (a popup's transparent parts stay transparent).</summary>
    public System.Windows.Media.Imaging.BitmapSource Image =>
        System.Windows.Media.Imaging.BitmapSource.Create(
            Width,
            Height,
            96,
            96,
            System.Windows.Media.PixelFormats.Bgra32,
            null,
            _bgra,
            _stride);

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

    /// <summary>Every colour inside a cell (for glyph checks).</summary>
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

    private string At(int x, int y)
    {
        int i = (y * _stride) + (x * 4);
        return $"#{_bgra[i + 2]:X2}{_bgra[i + 1]:X2}{_bgra[i]:X2}";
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
            _ = PrintWindow(hwnd, memory, 2 /* PW_RENDERFULLCONTENT */);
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
            _ = GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref header, 0);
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
