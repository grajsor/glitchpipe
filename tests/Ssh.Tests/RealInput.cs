using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>Real input was refused: the foreground window is not the one the test expects.</summary>
internal sealed class RealInputException(string message) : Exception(message);

/// <summary>
/// Real mouse and keyboard for tests on the build VM only (PLAN.md, TOOLING.md
/// "Real input on the build VM"): every method checks <see cref="Available"/>
/// and the expected foreground window, and releases what it pressed in a
/// <c>finally</c>. Tests that use it carry <c>[TestCategory("RealInput")]</c>
/// and call <see cref="SkipUnlessAvailable"/> first; everywhere else they are
/// Inconclusive with <see cref="Unavailable"/>.
/// </summary>
internal static class RealInput
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseMoveAbsolute = 0x0001 | 0x8000 | 0x4000; // MOVE | ABSOLUTE | VIRTUALDESK
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint RightDown = 0x0008;
    private const uint RightUp = 0x0010;
    private const uint KeyUp = 0x0002;

    public static string MarkerPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "real-input.enabled");

    /// <summary>True only on the build VM: the marker or the variable, an unlocked desktop, and the active console.</summary>
    public static bool Available => Unavailable.Length == 0;

    /// <summary>The reason a RealInput test is Inconclusive; empty when it may run.</summary>
    public static string Unavailable
    {
        get
        {
            bool allowed = File.Exists(MarkerPath) ||
                Environment.GetEnvironmentVariable("SSH_REAL_INPUT") == "1";
            if (!allowed)
            {
                return $"real input is off: no {MarkerPath} and SSH_REAL_INPUT is not 1";
            }

            if (AppDriver.DesktopIsLocked())
            {
                return "real input is off: the desktop is locked";
            }

            if (!IsActiveConsole())
            {
                return "real input is off: this process is not in the active console session";
            }

            return string.Empty;
        }
    }

    /// <summary>Brings a window to the foreground for real (the test host is its parent, so it may).</summary>
    public static void BringToForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            throw new RealInputException("no window to bring forward");
        }

        if (IsIconic(hwnd))
        {
            _ = ShowWindow(hwnd, 9 /* SW_RESTORE */);
        }

        for (int attempt = 0; attempt < 40; attempt++)
        {
            _ = SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd)
            {
                return;
            }

            Thread.Sleep(50);
        }

        // The foreground lock can refuse a background process; attach to the
        // foreground thread for the one call, as a person switching windows does.
        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
        uint current = GetCurrentThreadId();
        if (foregroundThread != 0 && foregroundThread != current)
        {
            _ = AttachThreadInput(current, foregroundThread, true);
            try
            {
                _ = SetForegroundWindow(hwnd);
            }
            finally
            {
                _ = AttachThreadInput(current, foregroundThread, false);
            }
        }

        if (GetForegroundWindow() == hwnd)
        {
            return;
        }

        throw new RealInputException(
            $"could not bring {hwnd} to the front; the foreground window is {GetForegroundWindow()}");
    }

    public static void SkipUnlessAvailable()
    {
        if (!Available)
        {
            Assert.Inconclusive(Unavailable);
        }
    }

    /// <summary>
    /// One click at the element's centre. <paramref name="ctrl"/> or
    /// <paramref name="shift"/> is held down from before the press to after the
    /// release, and released even when the click throws, so the desktop is never
    /// left with a modifier stuck.
    /// </summary>
    public static Task ClickAsync(AutomationElement element, IntPtr expectedForeground, bool right = false, bool ctrl = false, bool shift = false)
    {
        Check();
        CheckForeground(expectedForeground);
        (int x, int y) = Center(element);
        try
        {
            if (ctrl) PressKey(0x11, down: true);
            if (shift) PressKey(0x10, down: true);
            MoveTo(x, y);
            Press(right ? RightDown : LeftDown);
            Thread.Sleep(30); // a press the shell sees as a press, not a blip
        }
        finally
        {
            // One batch: a release that throws keeps no other from being sent.
            INPUT[] releases =
            [
                Mouse(right ? RightUp : LeftUp),
                .. shift ? [Key(0x10, 0, KeyUp)] : Array.Empty<INPUT>(),
                .. ctrl ? [Key(0x11, 0, KeyUp)] : Array.Empty<INPUT>(),
            ];
            Send(releases);
        }

        return Task.CompletedTask;
    }

    /// <summary>Two clicks at one point in one batch: they are within the double-click time and distance by construction.</summary>
    public static Task DoubleClickAsync(AutomationElement element, IntPtr expectedForeground)
    {
        Check();
        CheckForeground(expectedForeground);
        (int x, int y) = Center(element);
        try
        {
            MoveTo(x, y);
            Send([Mouse(LeftDown), Mouse(LeftUp)]);
            Thread.Sleep(80); // within the double-click time: the first click is handled before the second
            Send([Mouse(LeftDown), Mouse(LeftUp)]);
        }
        finally
        {
            Send([Mouse(LeftUp)]);
        }

        return Task.CompletedTask;
    }

    /// <summary>Two clicks at a screen point in one batch (a header's empty part has no element).</summary>
    public static Task DoubleClickAtAsync(Point point, IntPtr expectedForeground)
    {
        Check();
        CheckForeground(expectedForeground);
        try
        {
            MoveTo((int)Math.Round(point.X), (int)Math.Round(point.Y));
            Send([Mouse(LeftDown), Mouse(LeftUp)]);
            Thread.Sleep(80); // within the double-click time: the first click is handled before the second
            Send([Mouse(LeftDown), Mouse(LeftUp)]);
        }
        finally
        {
            Send([Mouse(LeftUp)]);
        }

        return Task.CompletedTask;
    }

    public static async Task DragAsync(
        AutomationElement from, Point to, IntPtr expectedForeground, Func<Task>? whileHeld = null, bool shift = false,
        Func<Task>? afterDrop = null)
    {
        // A drag's press is never a double-click's second press: two drags whose
        // rows end at the same spot, run within the double-click time (the build
        // laptop), opened the session instead of dragging it (gate 678).
        long since = Environment.TickCount64 - _lastLeftPress;
        uint doubleClick = GetDoubleClickTime();
        if (since >= 0 && since <= doubleClick)
        {
            await Task.Delay((int)(doubleClick - since) + 50).ConfigureAwait(false);
        }

        Check();
        CheckForeground(expectedForeground);
        (int x, int y) = Center(from);
        int targetX = (int)Math.Round(to.X);
        int targetY = (int)Math.Round(to.Y);
        bool released = false;
        try
        {
            MoveTo(x, y);
            Press(LeftDown);
            // A person moves the pointer, not teleports it: 15 steps of 15 ms.
            for (int step = 1; step <= 15; step++)
            {
                MoveTo(x + (((targetX - x) * step) / 15), y + (((targetY - y) * step) / 15));
                Thread.Sleep(15);
            }

            if (whileHeld is not null)
            {
                await whileHeld().ConfigureAwait(false);
            }

            if (shift)
            {
                PressKey(0x10, down: true);
            }

            Press(LeftUp);
            released = true;
            if (afterDrop is not null)
            {
                // Shift is still down here: the drop is read after the button goes up.
                await afterDrop().ConfigureAwait(false);
            }
        }
        finally
        {
            // One batch: a release that throws keeps no other from being sent.
            INPUT[] releases =
            [
                .. shift ? [Key(0x10, 0, KeyUp)] : Array.Empty<INPUT>(),
                .. released ? Array.Empty<INPUT>() : [Mouse(LeftUp)],
            ];
            if (releases.Length > 0)
            {
                Send(releases);
            }
        }
    }

    /// <summary>
    /// One key, down and up in one batch, only while a window of <paramref name="expectedProcess"/> is in front: the drawer and a
    /// menu are windows of their own. Null for an open jump list, which is the shell's.
    /// </summary>
    public static Task KeyAsync(int virtualKey, int? expectedProcess)
    {
        Check();
        IntPtr front = GetForegroundWindow();
        _ = GetWindowThreadProcessId(front, out uint process);
        if (expectedProcess is { } expected && process != expected)
        {
            throw new RealInputException($"the foreground window {front} is of process {process}, expected {expected}");
        }

        Send([Key(virtualKey, 0, 0), Key(virtualKey, 0, KeyUp)]);
        return Task.CompletedTask;
    }

    /// <summary>Physical pixels to SendInput's 0–65535 over the virtual screen (Review Focus 4).</summary>
    internal static (int X, int Y) ToAbsolute(double x, double y, Rect virtualScreen)
    {
        int ax = (int)Math.Round((x - virtualScreen.Left) * 65535 / virtualScreen.Width);
        int ay = (int)Math.Round((y - virtualScreen.Top) * 65535 / virtualScreen.Height);
        return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
    }

    private static void Check()
    {
        if (!Available)
        {
            throw new InvalidOperationException(Unavailable);
        }
    }

    private static void CheckForeground(IntPtr expected)
    {
        if (expected == IntPtr.Zero)
        {
            return; // the taskbar belongs to Explorer, not to this process
        }

        IntPtr actual = GetForegroundWindow();
        if (actual != expected)
        {
            throw new RealInputException($"the foreground window is {actual}, expected {expected}");
        }
    }

    private static (int X, int Y) Center(AutomationElement element)
    {
        Rect bounds = element.Current.BoundingRectangle;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new RealInputException($"the element has no bounds: {bounds}");
        }

        return ((int)Math.Round(bounds.Left + (bounds.Width / 2)), (int)Math.Round(bounds.Top + (bounds.Height / 2)));
    }

    private static void MoveTo(int x, int y)
    {
        // Physical pixels, as UI Automation's bounds (SystemParameters gives DIPs).
        Rect screen = new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        (int ax, int ay) = ToAbsolute(x, y, screen);
        Send([Mouse(MouseMoveAbsolute, ax, ay)]);
    }

    /// <summary>When the last real left press went down (Environment.TickCount64); WPF counts clicks from presses.</summary>
    private static long _lastLeftPress;

    private static void Press(uint flag)
    {
        Send([Mouse(flag)]);
        if (flag == LeftDown)
        {
            _lastLeftPress = Environment.TickCount64;
        }
    }

    private static void PressKey(int virtualKey, bool down) => Send([Key(virtualKey, 0, down ? 0u : KeyUp)]);

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0) => new()
    {
        Type = InputMouse,
        Union = new InputUnion { Mouse = new MouseInput { Dx = dx, Dy = dy, Flags = flags } },
    };

    private static INPUT Key(int virtualKey, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion { Keyboard = new KeyboardInput { Vk = (ushort)virtualKey, Scan = scan, Flags = flags } },
    };

    private static void Send(INPUT[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            throw new RealInputException($"SendInput sent {sent} of {inputs.Length} events (error {Marshal.GetLastWin32Error()})");
        }
    }

    private static bool IsActiveConsole()
    {
        uint console = WTSGetActiveConsoleSessionId();
        return ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) && session == console;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool join);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}
