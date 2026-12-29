using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Ssh.App;

// Windows' messages, keys, structures and functions that the tab uses.
public partial class SessionView
{
    private const int WmActivate = 0x0006;
    private const int WaInactive = 0;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    private const int WmKeyDown = 0x100;
    private const int WmKeyUp = 0x101;
    private const int WmChar = 0x102;
    private const int WmSysKeyDown = 0x104;
    private const int WmSysKeyUp = 0x105;
    private const int WmSysChar = 0x106;
    private const long KeyRepeated = 1L << 30; // in a key message's lParam: it was down already
    private const int WmPaste = 0x302;
    internal const int WmMouseMove = 0x200;
    internal const int WmLButtonDown = 0x201;
    internal const int WmLButtonUp = 0x202;
    internal const int WmLButtonDblClk = 0x203;
    internal const int WmRButtonDown = 0x204;
    internal const int WmRButtonUp = 0x205;
    internal const int WmRButtonDblClk = 0x206;
    internal const int WmMButtonDown = 0x207;
    internal const int WmMButtonUp = 0x208;
    internal const int WmMButtonDblClk = 0x209;
    internal const int WmMouseWheel = 0x20A;
    internal const int WmMouseHWheel = 0x20E;
    private const int WheelNotch = 120;
    internal const int FastWheelTurns = 5;
    internal const int WmCaptureChanged = 0x215;
    private const int WmFkshhCopy = 0x401; // the terminal patch's WM_FKSHH_COPY
    internal const int WmSetCursor = 0x20;
    internal const int WmMouseLeave = 0x2A3;
    private const int HtClient = 1;
    private const int IdcHand = 32649;
    private const uint TmeLeave = 0x00000002;
    internal const int MkLButton = 0x1;
    internal const int MkShift = 0x4;
    internal const int MkControl = 0x8;
    internal const int MkAnyButton = 0x1 | 0x2 | 0x10;
    private const int VkTab = 0x09;
    private const int VkI = 0x49;
    private const int VkReturn = 0x0D;
    private const int VkEscape = 0x1B;
    private const int VkShift = 0x10;
    private const int VkPrior = 0x21;
    private const int VkDown = 0x28;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventStruct
    {
        public int Size;
        public uint Flags;
        public IntPtr Track;
        public uint HoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TrackMouseEventStruct track);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] keys);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] keys);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern int GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int count);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
}
