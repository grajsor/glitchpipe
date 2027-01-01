using System.Windows.Interop;
using Microsoft.Terminal.Wpf;
using static Ssh.App.TabNative;

namespace Ssh.App;

/// <summary>The terminal's cell in pixels, the grid it makes, and where the pointer is in it.</summary>
internal sealed class TerminalCells
{
    private (int, int, uint, uint) _cellPixelsKey;

    public (int Width, int Height)? Pixels { get; private set; }

    public void FontChanged() => _cellPixelsKey = default;

    /// <summary>The zero-based cell under the pointer, clamped to the grid; <paramref name="inGrid"/> is false beside it.</summary>
    public (int Column, int Row) At(MSG msg, IntPtr window, TerminalControl? terminal, uint columns, uint rows, out bool inGrid)
    {
        var point = new NativePoint { X = (short)((long)msg.lParam & 0xFFFF), Y = (short)(((long)msg.lParam >> 16) & 0xFFFF) };
        if (msg.message == WmMouseWheel)
        {
            // Wheel messages carry screen coordinates.
            _ = ScreenToClient(window, ref point);
        }

        _ = GetClientRect(window, out NativeRect client);
        int width = Math.Max(client.Right - client.Left, 1);
        int height = Math.Max(client.Bottom - client.Top, 1);
        int gridColumns = (int)Math.Max(columns, 1);
        int gridRows = (int)Math.Max(rows, 1);

        // The renderer's own cell size (PLAN.md, Links): the strip below the last row is not spread over the rows.
        (int column, int row) = PixelsNow(width, height, terminal, columns, rows) is { } cell
            ? (point.X / cell.Width, point.Y / cell.Height)
            : (point.X * gridColumns / width, point.Y * gridRows / height);
        inGrid = point.X >= 0 && point.Y >= 0 && column < gridColumns && row < gridRows;
        return (Math.Clamp(column, 0, gridColumns - 1), Math.Clamp(row, 0, gridRows - 1));
    }

    /// <summary>
    /// The renderer's cell in pixels; null when the control cannot say. Asked again only when the terminal's size in
    /// pixels or cells changes, which a new font, zoom or DPI does.
    /// </summary>
    private (int Width, int Height)? PixelsNow(int width, int height, TerminalControl? terminal, uint columns, uint rows)
    {
        var key = (width, height, columns, rows);
        if (_cellPixelsKey != key && terminal is not null)
        {
            _cellPixelsKey = key;
            try
            {
                Pixels = TerminalNative.CellSize(terminal) is { Width: > 0, Height: > 0 } size ? size : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
            {
                Pixels = null;
            }
        }

        return Pixels;
    }

    /// <summary>
    /// For a move that a test posted the real pointer is elsewhere, and Windows would answer a request for the leave
    /// message at once.
    /// </summary>
    public static bool PointerOver(IntPtr window)
    {
        if (!GetCursorPos(out NativePoint point))
        {
            return false;
        }

        _ = ScreenToClient(window, ref point);
        _ = GetClientRect(window, out NativeRect client);
        return point.X >= client.Left && point.X < client.Right &&
               point.Y >= client.Top && point.Y < client.Bottom;
    }
}
