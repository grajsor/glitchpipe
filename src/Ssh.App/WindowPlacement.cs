using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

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
        double scale = ScaleOf(window);
        return new WindowPlacement(
            bounds.Left * scale,
            bounds.Top * scale,
            bounds.Width * scale,
            bounds.Height * scale,
            window.WindowState == WindowState.Maximized || (window.WindowState == WindowState.Minimized && ComesBackMaximized(window)));
    }

    /// <summary>
    /// The scaling of the monitor a window is on, against the system's: WPF gives and takes a window's place in the units
    /// of its own monitor, and a placement is in the system's (PLAN.md 5).
    /// </summary>
    internal static double ScaleOf(Window window) => VisualTreeHelper.GetDpi(window).DpiScaleX / SystemScale;

    private static double SystemScale => GetDpiForSystem() is var dpi and > 0 ? dpi / 96.0 : 1;

    /// <summary>The place as the screens are now (<see cref="Clamp"/>).</summary>
    internal static WindowPlacement OnScreens(WindowPlacement placement)
    {
        List<(Rect Work, double Scale)> monitors = Monitors();
        return Clamp(placement, VirtualScreen(), SystemParameters.WorkArea, [.. monitors.Select(monitor => monitor.Work)], [.. monitors.Select(monitor => monitor.Scale)]);
    }

    /// <summary>Whether at least half of it is still on the monitors there are.</summary>
    internal static bool IsOnScreens(WindowPlacement placement)
    {
        var rect = new Rect(placement.Left, placement.Top, placement.Width, placement.Height);
        return Monitors().Sum(monitor => Rect.Intersect(rect, monitor.Work) is { IsEmpty: false } shared ? shared.Width * shared.Height : 0) >= rect.Width * rect.Height / 2;
    }

    /// <summary>Puts a window, shown or not yet, on its place, maximised there if it was.</summary>
    internal static void Put(Window window, WindowPlacement placement)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.WindowState = WindowState.Normal; // a stale window.json may have started it maximised (M-4)
        if (Monitors().Exists(monitor => monitor.Scale != 1))
        {
            PutOnPixels(window, placement);
        }
        else
        {
            window.Left = placement.Left;
            window.Top = placement.Top;
            window.Width = placement.Width;
            window.Height = placement.Height;
        }

        if (placement.Maximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }

    /// <summary>
    /// With monitors of different scaling Left and Top mean another place on each. The first call brings the window to its
    /// monitor, where WPF scales it to that; the second gives it its size there.
    /// </summary>
    private static void PutOnPixels(Window window, WindowPlacement placement)
    {
        IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
        double scale = SystemScale;
        for (int i = 0; i < 2; i++)
        {
            _ = SetWindowPos(
                hwnd,
                IntPtr.Zero,
                (int)Math.Round(placement.Left * scale),
                (int)Math.Round(placement.Top * scale),
                (int)Math.Round(placement.Width * scale),
                (int)Math.Round(placement.Height * scale),
                SwpNoZOrder | SwpNoActivate);
        }
    }

    private static bool ComesBackMaximized(Window window)
    {
        var native = new NativePlacement { Length = Marshal.SizeOf<NativePlacement>() };
        return GetWindowPlacement(new WindowInteropHelper(window).Handle, ref native) && (native.Flags & RestoreToMaximized) != 0;
    }

    /// <summary>
    /// Raises a tiny size to the minimum; a mostly visible rectangle is shrunk to
    /// the work area of the monitor it is mostly on (<paramref name="workAreas"/>,
    /// else <paramref name="workArea"/>) and kept inside it; else the default,
    /// centred and fitted to the primary <paramref name="workArea"/> (PLAN.md).
    /// <paramref name="scales"/> is each monitor's scaling against the system's (1 without it): the minimum counts there.
    /// </summary>
    public static WindowPlacement Clamp(WindowPlacement placement, Rect virtualScreen, Rect workArea, IReadOnlyList<Rect>? workAreas = null, IReadOnlyList<double>? scales = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        Rect work = workArea;
        double scale = 1;
        Rect rect = Raised(1);
        double most = -1;
        IReadOnlyList<Rect> areas = workAreas ?? [workArea];
        for (int i = 0; i < areas.Count; i++)
        {
            double itsScale = scales is not null && i < scales.Count ? scales[i] : 1;
            Rect raised = Raised(itsScale);
            Rect shared = Rect.Intersect(raised, areas[i]);
            double area = shared.IsEmpty ? 0 : shared.Width * shared.Height;
            if (area > most)
            {
                (most, work, scale, rect) = (area, areas[i], itsScale, raised);
            }
        }

        Rect visible = Rect.Intersect(rect, virtualScreen);
        if (visible.IsEmpty || visible.Width * visible.Height < rect.Width * rect.Height / 2)
        {
            return Centered(workArea);
        }

        double width = Fit(rect.Width, work.Width, MinWidth * scale);
        double height = Fit(rect.Height, work.Height, MinHeight * scale);
        double left = Math.Clamp(rect.Left, work.Left, Math.Max(work.Left, work.Right - width));
        double top = Math.Clamp(rect.Top, work.Top, Math.Max(work.Top, work.Bottom - height));
        return placement with { Left = left, Top = top, Width = width, Height = height };

        Rect Raised(double by) => new(placement.Left, placement.Top, Math.Max(placement.Width, MinWidth * by), Math.Max(placement.Height, MinHeight * by));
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
    /// <see cref="SystemParameters.WorkArea"/>, and its own scaling against the system's; empty when Windows does not say.
    /// </summary>
    private static List<(Rect Work, double Scale)> Monitors()
    {
        var monitors = new List<(Rect Work, double Scale)>();
        double scale = SystemScale;
        _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                monitors.Add((
                    new Rect(
                        info.Work.Left / scale,
                        info.Work.Top / scale,
                        (info.Work.Right - info.Work.Left) / scale,
                        (info.Work.Bottom - info.Work.Top) / scale),
                    ScaleOf(monitor)));
            }

            return true;
        }, IntPtr.Zero);
        return monitors;
    }

    /// <summary>A monitor's scaling against the system's.</summary>
    internal static double ScaleOf(IntPtr monitor) =>
        GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 / SystemScale : 1;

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

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private const int RestoreToMaximized = 0x0002; // WPF_RESTORETOMAXIMIZED

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePlacement
    {
        public int Length;
        public int Flags;
        public int Show;
        public int MinimizedX;
        public int MinimizedY;
        public int MaximizedX;
        public int MaximizedY;
        public NativeRect Normal;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref NativePlacement placement);
}
