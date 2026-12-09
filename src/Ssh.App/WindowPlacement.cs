using System.IO;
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
    bool ImportOffered = false)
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
        Rect bounds = window.WindowState == WindowState.Maximized ? window.RestoreBounds : new Rect(window.Left, window.Top, window.Width, window.Height);
        return new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, window.WindowState == WindowState.Maximized);
    }

    /// <summary>Raises a tiny size to the minimum, keeps a mostly visible rectangle on screen, else centres the default.</summary>
    public static WindowPlacement Clamp(WindowPlacement placement, Rect virtualScreen, Rect workArea)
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

        double left = Math.Clamp(rect.Left, virtualScreen.Left, Math.Max(virtualScreen.Left, virtualScreen.Right - width));
        double top = Math.Clamp(rect.Top, virtualScreen.Top, Math.Max(virtualScreen.Top, virtualScreen.Bottom - height));
        return placement with { Left = left, Top = top, Width = width, Height = height };
    }

    private static WindowPlacement Centered(Rect workArea) => new(
        workArea.Left + Math.Max(0, (workArea.Width - DefaultWidth) / 2),
        workArea.Top + Math.Max(0, (workArea.Height - DefaultHeight) / 2),
        DefaultWidth,
        DefaultHeight,
        false);
}
