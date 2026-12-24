using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;

namespace Ssh.App;

/// <summary>
/// The window's normal bounds and maximized state, in <c>window.json</c> (state,
/// not a setting). The test seam is <c>SSH_WINDOW</c>.
/// </summary>
public sealed record WindowPlacement(
    double Left,
    double Top,
    double Width,
    double Height,
    bool Maximized,
    string? CrashNoticed = null,
    bool RdpClipboardNoticed = false,
    string? ForgetAtStart = null,
    bool RdpStripPinned = false,
    bool ImportOffered = false,
    double FilesLineShare = 0,
    bool JumpHostsNamed = false)
{
    public const double DefaultWidth = 1280;
    public const double DefaultHeight = 840;
    public const double MinWidth = 900;
    public const double MinHeight = 520;

    public static string FilePath =>
        Environment.GetEnvironmentVariable("SSH_WINDOW") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "window.json");

    public static WindowPlacement? Load(string? path = null)
    {
        string file = path ?? FilePath;
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            WindowPlacement? placement = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(file));
            return placement is { Width: > 0, Height: > 0 } &&
                double.IsFinite(placement.Left) && double.IsFinite(placement.Top) &&
                double.IsFinite(placement.Width) && double.IsFinite(placement.Height)
                ? placement
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Save(WindowPlacement placement, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        SafeFile.WriteAllText(path ?? FilePath, JsonSerializer.Serialize(placement));
    }

    public static WindowPlacement FromWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        Rect bounds = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.Width, window.Height)
            : window.RestoreBounds;
        return new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, window.WindowState == WindowState.Maximized);
    }

    /// <summary>
    /// Raises a tiny size to the minimum; a mostly visible rectangle is shrunk to
    /// the work area of the monitor it is mostly on (<paramref name="workAreas"/>,
    /// else <paramref name="workArea"/>) and kept inside it; else the default,
    /// centred and fitted to the primary <paramref name="workArea"/> (PLAN.md).
    /// </summary>
    public static WindowPlacement Clamp(WindowPlacement placement, Rect virtualScreen, Rect workArea, IReadOnlyList<Rect>? workAreas = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        double width = Math.Max(placement.Width, MinWidth);
        double height = Math.Max(placement.Height, MinHeight);
        var rect = new Rect(placement.Left, placement.Top, width, height);
        Rect visible = Rect.Intersect(rect, virtualScreen);
        if (visible.IsEmpty || visible.Width * visible.Height < rect.Width * rect.Height / 2)
        {
            return Centered(workArea);
        }

        Rect work = workArea;
        double most = -1;
        foreach (Rect candidate in workAreas ?? [workArea])
        {
            Rect shared = Rect.Intersect(rect, candidate);
            double area = shared.IsEmpty ? 0 : shared.Width * shared.Height;
            if (area > most)
            {
                most = area;
                work = candidate;
            }
        }

        width = Fit(width, work.Width, MinWidth);
        height = Fit(height, work.Height, MinHeight);
        double left = Math.Clamp(rect.Left, work.Left, Math.Max(work.Left, work.Right - width));
        double top = Math.Clamp(rect.Top, work.Top, Math.Max(work.Top, work.Bottom - height));
        return placement with { Left = left, Top = top, Width = width, Height = height };
    }

    /// <summary>The default size, shrunk to a smaller <paramref name="workArea"/> (not below the minimum), centred on it.</summary>
    public static WindowPlacement Centered(Rect workArea)
    {
        double width = Fit(DefaultWidth, workArea.Width, MinWidth);
        double height = Fit(DefaultHeight, workArea.Height, MinHeight);
        return new(
            workArea.Left + Math.Max(0, (workArea.Width - width) / 2),
            workArea.Top + Math.Max(0, (workArea.Height - height) / 2),
            width,
            height,
            false);
    }

    private static double Fit(double size, double room, double minimum) =>
        room > 0 ? Math.Max(minimum, Math.Min(size, room)) : size;

    /// <summary>
    /// Every monitor's work area in DIPs at the system DPI, the unit of
    /// <see cref="SystemParameters.WorkArea"/>; empty when Windows does not say.
    /// </summary>
    internal static List<Rect> MonitorWorkAreas()
    {
        var areas = new List<Rect>();
        double scale = GetDpiForSystem() / 96.0;
        if (scale <= 0)
        {
            return areas;
        }

        _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                areas.Add(new Rect(
                    info.Work.Left / scale,
                    info.Work.Top / scale,
                    (info.Work.Right - info.Work.Left) / scale,
                    (info.Work.Bottom - info.Work.Top) / scale));
            }

            return true;
        }, IntPtr.Zero);
        return areas;
    }

    /// <summary>The whole virtual screen in DIPs at the system DPI (PLAN.md 7.2).</summary>
    internal static Rect VirtualScreen() => new(
        SystemParameters.VirtualScreenLeft,
        SystemParameters.VirtualScreenTop,
        SystemParameters.VirtualScreenWidth,
        SystemParameters.VirtualScreenHeight);

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
