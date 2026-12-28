namespace Ssh.App;

/// <summary>
/// The remote desktop size for a surface: device pixels, rounded down to even and clamped, plus the control's two scale
/// factors (PLAN.md 3.13).
/// </summary>
public readonly record struct RdpFit(int Width, int Height, uint DesktopScale, uint DeviceScale);

/// <summary>Pure resize math and the RDP user/domain split; no COM, no window.</summary>
public static class RdpDisplay
{
    public const int MinDimension = 200;
    public const int MaxDimension = 8192;

    /// <summary><paramref name="dpiScale"/> is the monitor's scale: 1.0 = 100 %.</summary>
    public static RdpFit For(double widthDip, double heightDip, double dpiScale)
    {
        double percent = Math.Round(dpiScale * 100);
        if (!double.IsFinite(percent))
        {
            percent = 100;
        }

        uint desktopScale = (uint)Math.Clamp(percent, 100, 500);
        uint deviceScale = desktopScale >= 180 ? 180u : desktopScale >= 140 ? 140u : 100u;
        return new RdpFit(Dimension(widthDip, dpiScale), Dimension(heightDip, dpiScale), desktopScale, deviceScale);
    }

    private static int Dimension(double dip, double dpiScale)
    {
        double pixels = Math.Floor(dip * dpiScale);
        if (!double.IsFinite(pixels))
        {
            pixels = MinDimension;
        }

        pixels = Math.Clamp(pixels, MinDimension, MaxDimension);
        int even = (int)pixels & ~1;
        return Math.Clamp(even, MinDimension, MaxDimension);
    }

    /// <summary>Splits <c>DOMAIN\user</c> at the last backslash. <c>user@domain</c> (UPN) stays one user name, as in mstsc.</summary>
    public static (string User, string Domain) SplitUser(string typed)
    {
        ArgumentNullException.ThrowIfNull(typed);
        string value = typed.Trim();
        int slash = value.LastIndexOf('\\');
        return slash >= 0 && slash < value.Length - 1
            ? (value[(slash + 1)..], value[..slash])
            : (value, string.Empty);
    }
}
