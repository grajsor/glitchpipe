using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>
/// Holds every tab's surface (PLAN.md 7, tab groups). A child without bounds gets no size, hiding it. A terminal or RDP
/// window keeps its parent for life, except when moved between windows (PLAN.md 7.2).
/// </summary>
public sealed class TabGroupsPanel : Panel
{
    public static readonly DependencyProperty BoundsProperty = DependencyProperty.RegisterAttached(
        "Bounds",
        typeof(Rect?),
        typeof(TabGroupsPanel),
        // Measure too, or a tab whose bounds shrink is arranged at its old size and clipped.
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
