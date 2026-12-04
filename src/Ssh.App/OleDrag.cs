using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>
/// ole32's drag, so a data object can live off the window's thread (PLAN.md
/// 7.1). Only <c>Copy</c> is offered: nothing outside shh can move or delete an
/// original.
/// </summary>
internal static class OleDrag
{
    /// <summary>Over a pane of ours with Shift down: the pointer shows Windows' move cursor.</summary>
    public static bool ShowsMove { get; set; }

    /// <summary>The source's last key state: WPF's Drop may not carry Shift from the last DragOver.</summary>
    public static bool ShiftHeld { get; set; }

    /// <summary>Runs the drag on the window's thread; <paramref name="released"/> runs when the button is let go over a target.</summary>
    public static void Run(IntPtr dataObject, Action released)
    {
        ArgumentNullException.ThrowIfNull(released);
        _ = DoDragDrop(dataObject, new DropSource(released), CopyEffect, out _);
    }

    private const int CopyEffect = 1;

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropSource
    {
        [PreserveSig]
        int QueryContinueDrag(int escape, int keys);

        [PreserveSig]
        int GiveFeedback(int effect);
    }

    [ComVisible(true)]
    private sealed class DropSource(Action released) : IDropSource
    {
        public int QueryContinueDrag(int escape, int keys)
        {
            ShiftHeld = (keys & 4) != 0;
            if (escape != 0)
            {
                return 0x40101; // DRAGDROP_S_CANCEL
            }

            if ((keys & 1) == 0)
            {
                released();
                return 0x40100; // DRAGDROP_S_DROP
            }

            return 0; // S_OK
        }

        public int GiveFeedback(int effect)
        {
            _ = effect;
            if (!ShowsMove)
            {
                return 0x40102; // DRAGDROP_S_USEDEFAULTCURSORS
            }

            IntPtr cursor = LoadCursorW(GetModuleHandleW("ole32.dll"), (IntPtr)2);
            if (cursor != IntPtr.Zero)
            {
                _ = SetCursor(cursor);
            }

            return 0;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(IntPtr dataObject, IDropSource source, int effects, out int effect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandleW(string module);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);
}
