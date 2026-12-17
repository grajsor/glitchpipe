using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// The one content panel every tab's surface stays a child of (PLAN.md 7, tab
/// groups). Each child is arranged at its attached <see cref="BoundsProperty"/>;
/// a child without bounds is arranged to nothing, which is how a tab behind its
/// group's front tab is hidden. Nothing is ever reparented within a window: a
/// terminal or RDP window keeps its parent for the tab's whole life, except a
/// move between windows (PLAN.md 7.2), the one re-parent of a live native
/// window.
/// </summary>
public sealed class TabGroupsPanel : Panel
{
    public static readonly DependencyProperty BoundsProperty = DependencyProperty.RegisterAttached(
        "Bounds",
        typeof(Rect?),
        typeof(TabGroupsPanel),
        // Measure too, not only arrange: a child given less room than it was
        // last measured at is arranged at its measured size and clipped, so a
        // tab whose bounds shrink (leaving full screen, a divider, a smaller
        // window) would keep its old size.
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static Rect? GetBounds(UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (Rect?)element.GetValue(BoundsProperty);
    }

    public static void SetBounds(UIElement element, Rect? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(BoundsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            Rect? bounds = GetBounds(child);
            child.Measure(bounds is { } rect ? new Size(rect.Width, rect.Height) : new Size(0, 0));
        }

        return new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            Rect? bounds = GetBounds(child);
            child.Arrange(bounds ?? new Rect(0, 0, 0, 0));
        }

        return finalSize;
    }
}
