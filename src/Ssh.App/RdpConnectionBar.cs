using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>
/// Keeps the Remote Desktop control's own connection bar off the screen
/// (PLAN.md 3.13): the control shows it in full screen whatever
/// <c>DisplayConnectionBar</c> says, and its "connection information" ends the
/// process in this host. Any <c>BBarWindowClass</c> window of this process is
/// hidden the moment it is shown.
/// </summary>
internal static class RdpConnectionBar
{
    private const uint EventObjectShow = 0x8002;
    private const uint WinEventOutOfContext = 0;
    private const int SwHide = 0;
    private const string BarClass = "BBarWindowClass";

    private static WinEventProc? callback; // kept alive for the hook's lifetime
    private static IntPtr hook;

    private delegate void WinEventProc(IntPtr hook, uint @event, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    /// <summary>Installs the watch once, on the UI thread (its message loop delivers the events).</summary>
    public static void Watch()
    {
        if (hook != IntPtr.Zero)
        {
            return;
        }

        callback = OnShown;
        hook = SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, callback, (uint)Environment.ProcessId, 0, WinEventOutOfContext);
        if (hook == IntPtr.Zero)
        {
            RdpTrace.Write("connection-bar watch failed");
        }
    }

    private static void OnShown(IntPtr source, uint @event, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero)
        {
            return;
        }

        char[] name = new char[32];
        int length = GetClassName(hwnd, name, name.Length);
        if (length > 0 && name.AsSpan(0, length).SequenceEqual(BarClass))
        {
            _ = ShowWindow(hwnd, SwHide);
            RdpTrace.Write("connection-bar hidden");
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);
}
