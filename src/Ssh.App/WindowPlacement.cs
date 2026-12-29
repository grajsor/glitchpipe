using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>Normal bounds and maximized state in <c>window.json</c> (state, not a setting). Test seam: <c>SSH_WINDOW</c>.</summary>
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
    bool JumpHostsNamed = false,
    IReadOnlyDictionary<string, string>? CrashesNoticed = null,
    string? OtherSettingsNoticed = null,
    IReadOnlyDictionary<string, long>? PasswordsLeft = null)
{
    public const double DefaultWidth = 1280;
    public const double DefaultHeight = 840;
    public const double MinWidth = 900;
    public const double MinHeight = 520;

    internal WindowPlacement WithPasswordsLeft(IReadOnlyDictionary<string, long> more)
    {
        var left = new Dictionary<string, long>(PasswordsLeft ?? new Dictionary<string, long>());
        foreach ((string target, long written) in more)
        {
            left[target] = written;
        }

        return this with { PasswordsLeft = left.Count > 0 ? left : null };
    }

    /// <summary>Only those still as in <paramref name="done"/>: another copy may have noted one again.</summary>
    internal WindowPlacement WithoutPasswordsLeft(IEnumerable<KeyValuePair<string, long>> done)
    {
        Dictionary<string, long> left = (PasswordsLeft ?? new Dictionary<string, long>()).Except(done).ToDictionary();
        return this with { PasswordsLeft = left.Count > 0 ? left : null };
    }

    /// <summary>Another version's unknown fields, written back.</summary>
    [JsonInclude, JsonExtensionData]
    internal Dictionary<string, JsonElement>? Others { get; init; }

    public static string FilePath => AppFile.Window.FilePath;

    public static WindowPlacement? Load(string? path = null)
    {
        try
        {
            return Read(path is null ? AppFile.Window : AppFile.Window.At(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static WindowPlacement? Read(AppFile file)
    {
        try
        {
            return file.Read().Text is { } text &&
                JsonSerializer.Deserialize<WindowPlacement>(text) is { Width: > 0, Height: > 0 } placement &&
                double.IsFinite(placement.Left) && double.IsFinite(placement.Top) &&
                double.IsFinite(placement.Width) && double.IsFinite(placement.Height)
                ? placement
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// One step against all copies of the app; <paramref name="change"/> gets null for no or a damaged file. An
    /// unreadable file throws and stays, as it holds more than this change.
    /// </summary>
    internal static void Change(Func<WindowPlacement?, WindowPlacement> change)
    {
        using IDisposable alone = AppFile.Window.Lock();
        Save(change(Read(AppFile.Window)));
    }

    public static void Save(WindowPlacement placement, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        string text;
        try
        {
            text = JsonSerializer.Serialize(placement);
        }
        catch (JsonException)
        {
            text = JsonSerializer.Serialize(placement with { Others = null }); // half a character: readable, not writable
        }

        (path is null ? AppFile.Window : AppFile.Window.At(path)).Write(text);
    }

    /// <summary>
    /// Report names are times, so one older than the last told is no news, even if that was deleted. Another copy's
    /// telling does not count for this one's reports.
    /// </summary>
    internal bool CrashTold(string report) => string.CompareOrdinal(
        report,
        CrashesNoticed is not null && CrashReport.NamesExe(report) ? CrashesNoticed.GetValueOrDefault(SingleInstance.ThisExe) : CrashNoticed) <= 0;

    /// <summary>No change for an empty or told report.</summary>
    internal WindowPlacement WithCrashTold(string report) => report.Length == 0 || CrashTold(report) ? this : this with
    {
        CrashNoticed = string.CompareOrdinal(CrashNoticed, report) > 0 ? CrashNoticed : report,
        CrashesNoticed = new Dictionary<string, string>(CrashesNoticed ?? new Dictionary<string, string>()) { [SingleInstance.ThisExe] = report },
    };

    /// <summary>
    /// Left and Top are in system-scaling units, Width and Height in the monitor's (PLAN.md 5). With one scaling these
    /// are WPF's own.
    /// </summary>
    public static WindowPlacement FromWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        double own = VisualTreeHelper.GetDpi(window).DpiScaleX;
        double system = SystemScale;
        if (window.WindowState == WindowState.Normal && GetWindowRect(new WindowInteropHelper(window).Handle, out NativeRect rect))
        {
            // Not WPF's Left and Top: after a move to a monitor with another scaling they can still be in the old one's units.
            return new WindowPlacement(rect.Left / system, rect.Top / system, (rect.Right - rect.Left) / own, (rect.Bottom - rect.Top) / own, false);
        }

        Rect bounds = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.Width, window.Height)
            : window.RestoreBounds;
        return new WindowPlacement(
            bounds.Left * own / system,
            bounds.Top * own / system,
            bounds.Width,
            bounds.Height,
            window.WindowState == WindowState.Maximized || (window.WindowState == WindowState.Minimized && ComesBackMaximized(window)));
    }

    /// <summary>The default size, <paramref name="steps"/> times 32 DIP down and right.</summary>
    internal WindowPlacement Beside(int steps) => new(Left + (32 * steps), Top + (32 * steps), DefaultWidth, DefaultHeight, false);

    /// <summary>Within one unit, as minimise and restore round differently.</summary>
    internal bool IsAt(WindowPlacement other) =>
        Maximized == other.Maximized &&
        Math.Abs(Left - other.Left) < 1 && Math.Abs(Top - other.Top) < 1 &&
        Math.Abs(Width - other.Width) < 1 && Math.Abs(Height - other.Height) < 1;

    private static double SystemScale => GetDpiForSystem() is var dpi and > 0 ? dpi / 96.0 : 1;

    /// <summary>The place as the screens are now (<see cref="Clamp"/>).</summary>
    internal static WindowPlacement OnScreens(WindowPlacement placement)
    {
        (List<Rect> areas, List<double> scales) = Monitors();
        return Clamp(placement, VirtualScreen(), SystemParameters.WorkArea, areas, scales);
    }

    /// <summary>True when at least half is on a monitor.</summary>
    internal static bool IsOnScreens(WindowPlacement placement)
    {
        (List<Rect> areas, List<double> scales) = Monitors();
        return areas.Zip(scales, placement.ShareOn).Sum() >= 0.5;
    }

    /// <summary>Also for a window not yet shown; maximised there if it was.</summary>
    internal static void Put(Window window, WindowPlacement placement)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.WindowState = WindowState.Normal; // a stale window.json may have maximised it
        if (Monitors().Scales.TrueForAll(scale => scale == 1))
        {
            window.Left = placement.Left;
            window.Top = placement.Top;
            window.Width = placement.Width;
            window.Height = placement.Height;
            Maximize();
        }
        else if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            PutOnPixels(window, placement);
            Maximize();
        }
        else
        {
            window.SourceInitialized += OnSourceInitialized;
        }

        void OnSourceInitialized(object? sender, EventArgs e)
        {
            window.SourceInitialized -= OnSourceInitialized;
            PutOnPixels(window, placement);
            Maximize();
        }

        void Maximize()
        {
            if (placement.Maximized)
            {
                window.WindowState = WindowState.Maximized;
            }
        }
    }

    /// <summary>Across scalings, first move the window at no size to the target monitor so WPF rescales it, then place it.</summary>
    private static void PutOnPixels(Window window, WindowPlacement placement)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        (List<Rect> areas, List<double> scales) = Monitors();
        (Rect work, double scale) = placement.MostlyOn(areas, scales);
        Rect place = placement.At(scale);
        if (Math.Abs(VisualTreeHelper.GetDpi(window).DpiScaleX - (scale * SystemScale)) > 0.001)
        {
            Move(new Rect(work.Left, work.Top, 0, 0));
        }

        Move(place);

        void Move(Rect to) => _ = SetWindowPos(
            hwnd,
            IntPtr.Zero,
            (int)Math.Round(to.Left * SystemScale),
            (int)Math.Round(to.Top * SystemScale),
            (int)Math.Round(to.Width * SystemScale),
            (int)Math.Round(to.Height * SystemScale),
            SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>Its size, or the work area when maximised.</summary>
    internal Size ContentSize()
    {
        (List<Rect> areas, List<double> scales) = Monitors();
        if (!Maximized || areas.Count == 0)
        {
            return new Size(Width, Height);
        }

        (Rect work, double scale) = MostlyOn(areas, scales);
        return new Size(work.Width / scale, work.Height / scale);
    }

    /// <summary>Sets where it restores to, keeping it minimised.</summary>
    internal static void PutMinimized(Window window, WindowPlacement placement)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        double own = VisualTreeHelper.GetDpi(window).DpiScaleX;
        int left = (int)Math.Round(placement.Left * SystemScale);
        int top = (int)Math.Round(placement.Top * SystemScale);
        var place = new NativeRect
        {
            Left = left,
            Top = top,
            Right = left + (int)Math.Round(placement.Width * own),
            Bottom = top + (int)Math.Round(placement.Height * own),
        };
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var native = new NativePlacement { Length = Marshal.SizeOf<NativePlacement>() };
        if (!GetMonitorInfo(MonitorFromRect(ref place, MonitorDefaultToNearest), ref info) || !GetWindowPlacement(hwnd, ref native))
        {
            return;
        }

        // Windows counts this rectangle from the corner of the monitor's work area, not of the monitor.
        int x = info.Work.Left - info.Monitor.Left;
        int y = info.Work.Top - info.Monitor.Top;
        native.Normal = new NativeRect { Left = place.Left - x, Top = place.Top - y, Right = place.Right - x, Bottom = place.Bottom - y };
        native.Flags = placement.Maximized ? RestoreToMaximized : 0;
        native.Show = ShowMinimizedNoActivate;
        _ = SetWindowPlacement(hwnd, ref native);

        (List<Rect> areas, List<double> scales) = Monitors();
        if (areas.Count > 0 && Math.Abs(own - (placement.MostlyOn(areas, scales).Scale * SystemScale)) > 0.001)
        {
            window.StateChanged += OnBack; // its size differs on that monitor
        }

        void OnBack(object? sender, EventArgs e)
        {
            if (window.WindowState != WindowState.Minimized)
            {
                window.StateChanged -= OnBack;
                Put(window, IsOnScreens(placement) ? placement : OnScreens(placement)); // that monitor may have gone meanwhile
            }
        }
    }

    private static bool ComesBackMaximized(Window window)
    {
        var native = new NativePlacement { Length = Marshal.SizeOf<NativePlacement>() };
        return GetWindowPlacement(new WindowInteropHelper(window).Handle, ref native) && (native.Flags & RestoreToMaximized) != 0;
    }

    /// <summary>In system units; <paramref name="scale"/> is the monitor's relative scaling.</summary>
    private Rect At(double scale) => new(Left, Top, Width * scale, Height * scale);

    /// <summary>0 to 1. A share, not an area, as the window is bigger on a monitor with bigger scaling.</summary>
    private double ShareOn(Rect area, double scale) => Shared(At(scale), area) / (Width * Height * scale * scale);

    /// <summary>The monitor that most of it is on, or the first one.</summary>
    private (Rect Work, double Scale) MostlyOn(IReadOnlyList<Rect> areas, IReadOnlyList<double>? scales)
    {
        (Rect Work, double Scale) best = (areas[0], ScaleAt(0));
        double most = 0;
        for (int i = 0; i < areas.Count; i++)
        {
            double share = ShareOn(areas[i], ScaleAt(i));
            if (share > most)
            {
                (most, best) = (share, (areas[i], ScaleAt(i)));
            }
        }

        return best;

        double ScaleAt(int index) => scales is not null && index < scales.Count ? scales[index] : 1;
    }

    private static double Shared(Rect one, Rect other) => Rect.Intersect(one, other) is { IsEmpty: false } shared ? shared.Width * shared.Height : 0;

    /// <summary>
    /// Raises tiny sizes to the minimum. If mostly visible, shrinks into its monitor's work area
    /// (<paramref name="workAreas"/>, else <paramref name="workArea"/>); else the default, centred on the primary
    /// <paramref name="workArea"/>, keeping maximised (PLAN.md). <paramref name="scales"/> are relative to the system's
    /// (default 1).
    /// </summary>
    public static WindowPlacement Clamp(WindowPlacement placement, Rect virtualScreen, Rect workArea, IReadOnlyList<Rect>? workAreas = null, IReadOnlyList<double>? scales = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        IReadOnlyList<Rect> areas = workAreas is { Count: > 0 } ? workAreas : [workArea];
        WindowPlacement raised = placement with { Width = Math.Max(placement.Width, MinWidth), Height = Math.Max(placement.Height, MinHeight) };
        (Rect work, double scale) = raised.MostlyOn(areas, scales);
        Rect rect = raised.At(scale);
        if (Shared(rect, virtualScreen) < rect.Width * rect.Height / 2)
        {
            int primary = areas.ToList().IndexOf(workArea);
            return Centered(workArea, scales is not null && primary >= 0 && primary < scales.Count ? scales[primary] : 1) with { Maximized = placement.Maximized };
        }

        double width = Fit(raised.Width, work.Width / scale, MinWidth);
        double height = Fit(raised.Height, work.Height / scale, MinHeight);
        double left = Math.Clamp(rect.Left, work.Left, Math.Max(work.Left, work.Right - (width * scale)));
        double top = Math.Clamp(rect.Top, work.Top, Math.Max(work.Top, work.Bottom - (height * scale)));
        return placement with { Left = left, Top = top, Width = width, Height = height };
    }

    /// <summary>The default size, shrunk to a smaller <paramref name="workArea"/> (not below the minimum), centred on it.</summary>
    public static WindowPlacement Centered(Rect workArea, double scale = 1)
    {
        double width = Fit(DefaultWidth, workArea.Width / scale, MinWidth);
        double height = Fit(DefaultHeight, workArea.Height / scale, MinHeight);
        return new(
            workArea.Left + Math.Max(0, (workArea.Width - (width * scale)) / 2),
            workArea.Top + Math.Max(0, (workArea.Height - (height * scale)) / 2),
            width,
            height,
            false);
    }

    private static double Fit(double size, double room, double minimum) =>
        room > 0 ? Math.Max(minimum, Math.Min(size, room)) : size;

    /// <summary>
    /// Work areas in system-DPI DIPs, as <see cref="SystemParameters.WorkArea"/>, with relative scalings; empty when
    /// Windows does not say.
    /// </summary>
    private static (List<Rect> Areas, List<double> Scales) Monitors()
    {
        List<Rect> areas = [];
        List<double> scales = [];
        double scale = SystemScale;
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
                scales.Add(ScaleOf(monitor));
            }

            return true;
        }, IntPtr.Zero);
        return (areas, scales);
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);

    private const int RestoreToMaximized = 0x0002; // WPF_RESTORETOMAXIMIZED
    private const int ShowMinimizedNoActivate = 7; // SW_SHOWMINNOACTIVE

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr hwnd, ref NativePlacement placement);
}
