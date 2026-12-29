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

// The driver: posted keys, clicks and drags.
internal sealed partial class AppDriver
{
    private static int _chordMarker;

    // Counted with SSH_ACCEPTANCE_TIME=1, as the times in AppDriver.cs.
    internal static long _inputDelayMs;
    internal static long _inputDelayCount;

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
            long pauseBegan = Stopwatch.GetTimestamp();
            Thread.Sleep(400); // the pills' 150 ms slide and the reorder
            WaitTrace.Add("pause", (long)Stopwatch.GetElapsedTime(pauseBegan).TotalMilliseconds, "the drag's release");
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
        await PauseAsync(100);
        await MoveAsync(hwnd, start, end, 0);
        await PauseAsync(400); // as long as a drop would take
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

    /// <summary>Escape goes to the window with the keyboard focus, a popup included.</summary>
    public IntPtr LastPostedWindow { get; private set; }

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
        await PauseAsync(400);
    }

    /// <summary>
    /// Whether the app's UI thread has taken every message posted to it before
    /// this call (a posted press, say) through its message filters, within
    /// <paramref name="timeout"/>. A marker posted to the main window after
    /// them is written to the key trace by the app's thread filter
    /// (MainWindow.TraceKeys); one thread's posted messages are taken in the
    /// order they were posted, whichever of its windows they are for, so the
    /// marker's line proves that the overlay's filter saw the earlier press,
    /// whether or not WPF acted on it.
    /// </summary>
    public async Task<bool> PostedMessagesTakenAsync(TimeSpan timeout)
    {
        long marker = Interlocked.Increment(ref _chordMarker);
        if (!PostMessage(MainWindowHandle, ChordMarkerMessage, (nint)marker, 0))
        {
            throw new InvalidOperationException($"the marker could not be posted to the main window 0x{MainWindowHandle:X}");
        }

        string needle = $"chord-marker {marker}";
        try
        {
            await WaitAsync(
                () => TraceContains(needle) ? needle : null,
                timeout,
                $"the app to take the posted messages (marker {marker})");
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);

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

        await PauseAsync(150);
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
}
