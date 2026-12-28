using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// Scrolls a truncated tab title back and forth while the pointer rests on its pill, whatever Windows' animation
/// setting says (PLAN.md 7). The title stays in the template's clipping box, and <see cref="TitleMarquee"/> moves it. A
/// title that fits never moves.
/// </summary>
public static class TitleScroller
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(TitleScroller),
        new PropertyMetadata(false, OnEnabledChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(Scroller),
        typeof(TitleScroller),
        new PropertyMetadata(null));

    private static readonly DependencyPropertyDescriptor TextDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));

    /// <summary>The slot: the clipping box's MaxWidth, the pill's title width (PLAN.md 7).</summary>
    private static readonly DependencyPropertyDescriptor SlotDescriptor =
        DependencyPropertyDescriptor.FromProperty(FrameworkElement.MaxWidthProperty, typeof(FrameworkElement));

    /// <summary>
    /// Starts the scroll of <paramref name="title"/> without the hover delay. False when the title has no scroller, or
    /// fits.
    /// </summary>
    public static bool Start(TextBlock title) =>
        title?.GetValue(StateProperty) is Scroller scroller && scroller.StartScroll();

    /// <summary>The DIP a scrolling title travels; 0 when not scrolling.</summary>
    public static double Distance(TextBlock title) =>
        title?.GetValue(StateProperty) is Scroller { Scrolling: true } scroller ? scroller.Overflow : 0;

    public static bool IsScrolling(TextBlock title) =>
        title?.GetValue(StateProperty) is Scroller { Scrolling: true };

    public static void SetEnabled(DependencyObject element, bool value) =>
        element.SetValue(EnabledProperty, value);

    public static bool GetEnabled(DependencyObject element) =>
        (bool)element.GetValue(EnabledProperty);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock title)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            if (title.IsLoaded)
            {
                Attach(title);
            }
            else
            {
                title.Loaded += OnLoaded;
            }
        }
        else
        {
            title.Loaded -= OnLoaded;
            Detach(title);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock title)
        {
            title.Loaded -= OnLoaded;
            Attach(title);
        }
    }

    private static void Attach(TextBlock title)
    {
        if (title.GetValue(StateProperty) is not null ||
            ClipOf(title) is not { } clip ||
            AncestorButton(title) is not { } pill)
        {
            return;
        }

        var scroller = new Scroller(title, clip, pill);
        title.SetValue(StateProperty, scroller);
        scroller.Attach();
    }

    private static void Detach(TextBlock title)
    {
        if (title.GetValue(StateProperty) is Scroller scroller)
        {
            scroller.Detach();
            title.ClearValue(StateProperty);
        }
    }

    private static Button? AncestorButton(DependencyObject element)
    {
        DependencyObject? current = VisualTreeHelper.GetParent(element);
        while (current is not null)
        {
            if (current is Button button)
            {
                return button;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    /// <summary>The template's clipping box: the title may be wider than it while scrolling.</summary>
    private static FrameworkElement? ClipOf(DependencyObject element)
    {
        DependencyObject? current = VisualTreeHelper.GetParent(element);
        while (current is not null)
        {
            if (current is FrameworkElement { ClipToBounds: true } clip)
            {
                return clip;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private sealed class Scroller
    {
        private readonly TextBlock _title;
        private readonly FrameworkElement _clip;
        private readonly Button _pill;
        private readonly TranslateTransform _shift = new();
        private readonly DispatcherTimer _hover;
        private readonly Stopwatch _since = new();
        private double _overflow;
        private bool _scrolling;

        public Scroller(TextBlock title, FrameworkElement clip, Button pill)
        {
            _title = title;
            _clip = clip;
            _pill = pill;
            _hover = new DispatcherTimer(DispatcherPriority.Normal, title.Dispatcher)
            {
                Interval = TitleMarquee.Delay,
            };
            _hover.Tick += (_, _) => Begin();
        }

        public void Attach()
        {
            _pill.MouseEnter += OnEnter;
            _pill.MouseLeave += OnLeave;
            _pill.PreviewMouseDown += OnPress;
            SlotDescriptor.AddValueChanged(_clip, OnSlotChanged);
            _title.Unloaded += OnUnloaded;
            TextDescriptor.AddValueChanged(_title, OnTextChanged);
            _title.RenderTransform = _shift;

            // The hover scroll shows the whole title, so the tooltip that
            // repeated it goes (a local value over the template's binding).
            _title.ToolTip = null;
        }

        public void Detach()
        {
            Stop();
            _pill.MouseEnter -= OnEnter;
            _pill.MouseLeave -= OnLeave;
            _pill.PreviewMouseDown -= OnPress;
            SlotDescriptor.RemoveValueChanged(_clip, OnSlotChanged);
            _title.Unloaded -= OnUnloaded;
            TextDescriptor.RemoveValueChanged(_title, OnTextChanged);
            _title.RenderTransform = null;
            _title.ClearValue(FrameworkElement.ToolTipProperty);
        }

        /// <summary>
        /// A drag reorder can unload a pill and bring it back: detach fully, state marker too (or it never scrolls
        /// again), and reattach on load.
        /// </summary>
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            TitleScroller.Detach(_title);
            if (GetEnabled(_title))
            {
                _title.Loaded -= OnLoaded;
                _title.Loaded += OnLoaded;
            }
        }

        /// <summary>
        /// Scrolls even with Windows' animations off, as Remote Desktop often has them: the user holds the pointer
        /// there on purpose (PLAN.md 7).
        /// </summary>
        private void OnEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!_scrolling && Overflows())
            {
                _hover.Start();
            }
        }

        private void OnLeave(object sender, System.Windows.Input.MouseEventArgs e) => Stop();

        private void OnPress(object sender, System.Windows.Input.MouseButtonEventArgs e) => Stop();

        /// <summary>
        /// A relayout changed the slot. The box's size is not watched: starting a scroll can widen it, which stopped
        /// that scroll.
        /// </summary>
        private void OnSlotChanged(object? sender, EventArgs e) => Stop();

        private void OnTextChanged(object? sender, EventArgs e) => Stop();

        public bool Scrolling => _scrolling;

        public double Overflow => _overflow;

        private void Begin()
        {
            _hover.Stop();
            if (_pill.IsMouseOver)
            {
                _ = StartScroll();
            }
        }

        public bool StartScroll()
        {
            if (_scrolling)
            {
                return false;
            }

            // Lay out the whole text; the box clips it. ClearBinding cannot lift the template's width binding, so a
            // local value overrides it; Stop clears that.
            _title.TextTrimming = TextTrimming.None;
            _title.MaxWidth = double.PositiveInfinity;

            // Measured by WPF: FormattedText came out some pixels short.
            _title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double overflow = _title.DesiredSize.Width - SlotWidth();
            if (overflow <= 0.5)
            {
                Pin();
                return false;
            }

            _overflow = overflow;
            _scrolling = true;
            _shift.X = 0;
            _since.Restart();
            CompositionTarget.Rendering += Render;
            return true;
        }

        private void Render(object? sender, EventArgs e)
        {
            if (!_scrolling)
            {
                return;
            }

            _shift.X = -TitleMarquee.OffsetAt(_since.Elapsed, _overflow);
        }

        private void Stop()
        {
            _hover.Stop();
            if (!_scrolling)
            {
                return;
            }

            _scrolling = false;
            CompositionTarget.Rendering -= Render;
            _shift.X = 0;
            Pin();
        }

        /// <summary>Back to the trimmed title in its slot (the template's width binding).</summary>
        private void Pin()
        {
            _title.ClearValue(FrameworkElement.MaxWidthProperty);
            _title.TextTrimming = TextTrimming.CharacterEllipsis;
        }

        private bool Overflows() => NaturalWidth() - SlotWidth() > 0.5;

        /// <summary>The slot, else the box's width.</summary>
        private double SlotWidth() =>
            double.IsFinite(_clip.MaxWidth) && _clip.MaxWidth > 0
                ? _clip.MaxWidth
                : _clip.ActualWidth;

        private double NaturalWidth()
        {
            var typeface = new Typeface(
                _title.FontFamily,
                _title.FontStyle,
                _title.FontWeight,
                _title.FontStretch);
            var text = new FormattedText(
                _title.Text,
                CultureInfo.CurrentUICulture,
                _title.FlowDirection,
                typeface,
                _title.FontSize,
                Brushes.Black,
                null,
                TextOptions.GetTextFormattingMode(_title),
                VisualTreeHelper.GetDpi(_title).PixelsPerDip);
            return text.WidthIncludingTrailingWhitespace;
        }
    }
}
