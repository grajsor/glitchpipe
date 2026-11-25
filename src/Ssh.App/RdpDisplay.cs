namespace Ssh.App;

/// <summary>
/// The remote desktop size for a surface: device pixels, rounded down to even
/// and clamped, and the two scale factors the control takes (PLAN.md 3.13).
/// </summary>
public readonly record struct RdpFit(int Width, int Height, uint DesktopScale, uint DeviceScale);

/// <summary>Pure resize math and the RDP user/domain split; no COM, no window.</summary>
public static class RdpDisplay
{
    public const int MinDimension = 200;
    public const int MaxDimension = 8192;

    /// <summary>
    /// A surface of <paramref name="widthDip"/> × <paramref name="heightDip"/> on
    /// a monitor whose scale is <paramref name="dpiScale"/> (1.0 = 100 %).
    /// </summary>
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

    /// <summary>
    /// <c>DOMAIN\user</c> is split at the last backslash; <c>user@domain</c> is a
    /// user name (UPN) and is not split, as mstsc leaves it.
    /// </summary>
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
