using System.Windows;

namespace Ssh.App;

/// <summary>Where the session drawer opens relative to the keyboard tab group (PLAN.md 7).</summary>
public enum DrawerPlacement
{
    Group,
    Plus,
    Window,
}

/// <summary>The drawer's geometry in the content area's coordinates (PLAN.md 7, drawerPlacement).</summary>
internal static class DrawerPlacing
{
    public const double Width = 300;

    public static Rect Bounds(DrawerPlacement placement, Rect area, Rect group, double plusLeft, double desiredHeight)
    {
        switch (placement)
        {
            case DrawerPlacement.Window:
                return new Rect(area.Left, area.Top, Width, area.Height);
            case DrawerPlacement.Plus:
                return new Rect(ClampLeft(plusLeft, area), group.Top, Width, Math.Min(desiredHeight, group.Height));
            default:
                return new Rect(ClampLeft(group.Left, area), group.Top, Width, group.Height);
        }
    }

    private static double ClampLeft(double left, Rect area) => Math.Max(area.Left, Math.Min(left, area.Right - Width));
}
