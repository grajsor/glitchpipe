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

// The driver: windows, their places and what lies over them.
internal sealed partial class AppDriver
{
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

    /// <summary>
    /// The whole primary screen as a PNG in the temp folder, named after
    /// <paramref name="what"/> (small letters and dashes: the sweep of old
    /// leftovers knows it by its name); returns the path, or a note when the capture
    /// fails. For a failure no trace explains: what was on screen where the test
    /// clicked. Never in <c>SSH_KEY_TRACE_DIR</c>: that goes into the run's zip,
    /// which anyone can download, and this is somebody's desktop.
    /// </summary>
    public static string ScreenShot(string what)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), $"ssh-screen-{what}-{Guid.NewGuid():N}.png");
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

    /// <summary>Brings the app window to the front, on any machine: whoever types there types into it from now on (attaching to the foreground thread when the lock refuses).</summary>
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

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
}
