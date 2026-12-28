using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>The open windows (PLAN.md 7.2): order, numbers, and a tab drag's hit test.</summary>
internal static class AppWindows
{
    public const string NumberProperty = "GlitchPipe.Window";

    private static readonly List<MainWindow> Windows = [];
    private static readonly List<MainWindow> ActivationOrder = [];
    private static readonly Dictionary<MainWindow, int> Numbers = [];
    private static readonly Dictionary<IntPtr, MainWindow> ByHandle = [];
    private static int _next;

    /// <summary>Exit, logoff or Restart Now is closing all windows, so all is recorded and saved only once (PLAN.md 7.2).</summary>
    public static bool Quitting { get; set; }

    /// <summary>In open order.</summary>
    public static IReadOnlyList<MainWindow> All => Windows;

    /// <summary>
    /// The highest of ours in the z order, as activation raises a window before WPF says Activated. Else the last
    /// activated, else the last opened.
    /// </summary>
    public static MainWindow? Last
    {
        get
        {
            MainWindow? top = null;
            _ = EnumWindows(
                (hwnd, _) =>
                {
                    if (ByHandle.TryGetValue(hwnd, out MainWindow? window) && Windows.Contains(window) && IsWindowVisible(hwnd) && !IsIconic(hwnd))
                    {
                        top = window;
                        return false;
                    }

                    return true;
                },
                IntPtr.Zero);
            return top ?? ActivationOrder.LastOrDefault(Windows.Contains) ?? Windows.LastOrDefault();
        }
    }

    /// <summary>Handoffs go to the window activated last (PLAN.md 7.2).</summary>
    public static void Activated(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!Windows.Contains(window))
        {
            return;
        }

        _ = ActivationOrder.Remove(window);
        ActivationOrder.Add(window);
    }

    /// <summary>The window activated last among <paramref name="windows"/>, or the last opened among them.</summary>
    public static MainWindow? LastAmong(IReadOnlyCollection<MainWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (windows.Count == 0)
        {
            return null;
        }

        for (int index = ActivationOrder.Count - 1; index >= 0; index--)
        {
            if (windows.Contains(ActivationOrder[index]))
            {
                return ActivationOrder[index];
            }
        }

        return Windows.LastOrDefault(windows.Contains) ?? windows.First();
    }

    /// <summary>1-based creation number, never reused in the process; 0 for null or an unknown window.</summary>
    public static int NumberOf(MainWindow? window) =>
        window is not null && Numbers.TryGetValue(window, out int number) ? number : 0;

    public static MainWindow? Holding(IAppTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return Windows.FirstOrDefault(window => window.Tabs.Contains(tab));
    }

    public static void Register(MainWindow window, IntPtr hwnd)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (hwnd == IntPtr.Zero || Numbers.ContainsKey(window))
        {
            return;
        }

        _next++;
        Numbers[window] = _next;
        Windows.Add(window);
        ByHandle[hwnd] = window;
        _ = SetProp(hwnd, NumberProperty, (IntPtr)_next);
    }

    /// <summary>Safe to repeat; also hands the app's main window on.</summary>
    public static void Unregister(MainWindow window, IntPtr hwnd)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (hwnd != IntPtr.Zero)
        {
            _ = RemoveProp(hwnd, NumberProperty);
            ByHandle.Remove(hwnd);
        }

        _ = Windows.Remove(window);
        _ = ActivationOrder.Remove(window);
        _ = Numbers.Remove(window); // so closed windows are not kept
        if (Application.Current is { } app)
        {
            app.MainWindow = Windows.FirstOrDefault();
        }
    }

    /// <summary>
    /// The app window under <paramref name="screenPixels"/>; null if another program's is there (a drop tears off).
    /// Skips hidden, minimised, cloaked and click-through windows and the app's popups and dialogs. A disabled window
    /// counts: the caller decides.
    /// </summary>
    public static MainWindow? At(Point screenPixels)
    {
        MainWindow? hit = null;
        uint own = (uint)Environment.ProcessId;
        _ = EnumWindows(
            (hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) ||
                    IsIconic(hwnd) ||
                    (GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() & WsExTransparent) != 0 ||
                    (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0) ||
                    !GetWindowRect(hwnd, out NativeRect rect) ||
                    screenPixels.X < rect.Left || screenPixels.X >= rect.Right ||
                    screenPixels.Y < rect.Top || screenPixels.Y >= rect.Bottom)
                {
                    return true;
                }

                if (ByHandle.TryGetValue(hwnd, out MainWindow? window))
                {
                    hit = window;
                    return false;
                }

                return GetWindowThreadProcessId(hwnd, out uint process) != 0 && process == own;
            },
            IntPtr.Zero);
        return hit;
    }

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20;
    private const int DwmwaCloaked = 14;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    /// <summary>The app's window in front, also through its dialog.</summary>
    public static MainWindow? InFront() =>
        ByHandle.TryGetValue(RootOwner(GetForegroundWindow()), out MainWindow? window) && Windows.Contains(window) ? window : null;

    /// <summary>Also true for a dialog or popup of it.</summary>
    public static bool IsOf(Window window, IntPtr hwnd) =>
        hwnd != IntPtr.Zero && RootOwner(hwnd) == new WindowInteropHelper(Root(window)).Handle;

    /// <summary>Not GA_ROOTOWNER: it follows GetParent, which finds owners of WS_POPUP windows only, and a WPF dialog is none.</summary>
    private static IntPtr RootOwner(IntPtr hwnd)
    {
        hwnd = GetAncestor(hwnd, 2 /* GA_ROOT */);
        while (GetWindow(hwnd, 4 /* GW_OWNER */) is var owner && owner != IntPtr.Zero)
        {
            hwnd = owner;
        }

        return hwnd;
    }

    /// <summary>
    /// The user works in another of the app's windows (dialogs count as their owner). Then nothing here may take the
    /// keyboard (PLAN.md 7.2): any focus, WPF's too, would bring this window forward.
    /// </summary>
    public static bool AnotherInFront(Window window) => InFront() is { } front && !ReferenceEquals(front, Root(window));

    private static Window Root(Window window)
    {
        while (window.Owner is { } owner)
        {
            window = owner;
        }

        return window;
    }

    /// <summary>
    /// For PreviewGotKeyboardFocus. While another of our windows is in front, the field gets the keyboard only once
    /// this window comes forward. True when held back.
    /// </summary>
    public static bool HoldFocus(Window window, KeyboardFocusChangedEventArgs e)
    {
        // Windows' focus is already here when the user is coming to this window.
        if (e.NewFocus is not UIElement field || !AnotherInFront(window) || IsOf(window, GetFocus()))
        {
            return false;
        }

        e.Handled = true;
        if (field is Window)
        {
            return true; // nobody types there
        }

        IInputElement? before = Held.TryGetValue(window, out HeldField? was) ? was.Before : FocusManager.GetFocusedElement(window);
        Held.AddOrUpdate(window, new HeldField(field, before));
        window.Activated -= GiveHeld;
        window.Activated += GiveHeld;
        return true;
    }

    private sealed record HeldField(UIElement Field, IInputElement? Before);

    private static readonly ConditionalWeakTable<Window, HeldField> Held = new();

    /// <summary>WPF alone would focus what had it before.</summary>
    private static void GiveHeld(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        window.Activated -= GiveHeld;
        if (!Held.TryGetValue(window, out HeldField? held))
        {
            return;
        }

        _ = Held.Remove(window);
        _ = window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            // The activating click may have chosen another field or tab.
            IInputElement? now = FocusManager.GetFocusedElement(window);
            if (held.Field.IsVisible && (now is null || ReferenceEquals(now, held.Before) || ReferenceEquals(now, held.Field)) &&
                (window is not MainWindow main || (main.TabMayTakeKeyboard && !main.InAnotherTab(held.Field))))
            {
                _ = held.Field.Focus();
            }
        });
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    /// <summary>False under a native modal dialog (Save As, Browse), which WPF's IsEnabled does not see.</summary>
    public static bool IsNativeEnabled(IntPtr hwnd) => IsWindowEnabled(hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProp(IntPtr hwnd, string name, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "RemovePropW", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr hwnd, string name);
}
