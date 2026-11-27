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
/// Scrolls a truncated tab title back and forth while the pointer rests on its
/// pill (DESIGNGUIDE.md 8). The title stays in the template's clipping box; the
/// move is a translation driven by <see cref="TitleMarquee"/>. A title that
/// fits never moves, and reduced motion leaves the tooltip in place.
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
        private Binding? _maxWidthBinding;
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
            _maxWidthBinding = BindingOperations.GetBinding(_title, FrameworkElement.MaxWidthProperty);
            _pill.MouseEnter += OnEnter;
            _pill.MouseLeave += OnLeave;
            _pill.PreviewMouseDown += OnPress;
            _clip.SizeChanged += OnClipSizeChanged;
            _title.Unloaded += OnUnloaded;
            TextDescriptor.AddValueChanged(_title, OnTextChanged);
            SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
            _title.RenderTransform = _shift;
            ApplyTooltip();
        }

        public void Detach()
        {
            Stop();
            _pill.MouseEnter -= OnEnter;
            _pill.MouseLeave -= OnLeave;
            _pill.PreviewMouseDown -= OnPress;
            _clip.SizeChanged -= OnClipSizeChanged;
            _title.Unloaded -= OnUnloaded;
            TextDescriptor.RemoveValueChanged(_title, OnTextChanged);
            SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
            _title.RenderTransform = null;
            _title.ToolTip = _title.Text;
        }

        /// <summary>
        /// Unloaded (a drag reorder can move a pill out of the tree and back):
        /// let go of everything, the state marker included, and attach again
        /// when the title is loaded once more. Detaching only this scroller
        /// left the marker set, so the title never scrolled again.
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

        private void OnEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            ApplyTooltip();
            if (SystemParameters.ClientAreaAnimation && !_scrolling && Overflows())
            {
                _hover.Start();
            }
        }

        private void OnLeave(object sender, System.Windows.Input.MouseEventArgs e) => Stop();

        private void OnPress(object sender, System.Windows.Input.MouseButtonEventArgs e) => Stop();

        private void OnClipSizeChanged(object sender, SizeChangedEventArgs e) => Stop();

        private void OnTextChanged(object? sender, EventArgs e)
        {
            Stop();
            ApplyTooltip();
        }

        private void OnSystemParameterChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) ||
                e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            {
                if (!_title.Dispatcher.CheckAccess())
                {
                    _ = _title.Dispatcher.BeginInvoke(
                        () => OnSystemParameterChanged(sender, e));
                    return;
                }

                if (!ReferenceEquals(_title.GetValue(StateProperty), this))
                {
                    return;
                }

                if (!SystemParameters.ClientAreaAnimation)
                {
                    Stop();
                }

                ApplyTooltip();
            }
        }

        private void Begin()
        {
            _hover.Stop();
            if (_scrolling || !SystemParameters.ClientAreaAnimation || !_pill.IsMouseOver)
            {
                return;
            }

            double overflow = NaturalWidth() - AvailableWidth();
            if (overflow <= 0.5)
            {
                return;
            }

            _overflow = overflow;
            _scrolling = true;
            _title.TextTrimming = TextTrimming.None;

            // The title must be laid out wide enough to hold the rest of its
            // text; the box clips what is beyond the pill. Restored on stop.
            BindingOperations.ClearBinding(_title, FrameworkElement.MaxWidthProperty);
            _shift.X = 0;
            _since.Restart();
            CompositionTarget.Rendering += Render;
        }

        private void Render(object? sender, EventArgs e)
        {
            if (!_scrolling)
            {
                return;
            }

            if (!SystemParameters.ClientAreaAnimation)
            {
                Stop();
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
            _title.TextTrimming = TextTrimming.CharacterEllipsis;
            RestoreWidthBinding();
        }

        private void RestoreWidthBinding()
        {
            if (_maxWidthBinding is not null)
            {
                BindingOperations.SetBinding(_title, FrameworkElement.MaxWidthProperty, _maxWidthBinding);
            }
            else if (double.IsPositiveInfinity(_title.MaxWidth))
            {
                _title.MaxWidth = _clip.MaxWidth;
            }
        }

        private bool Overflows() => NaturalWidth() - AvailableWidth() > 0.5;

        private double AvailableWidth() =>
            double.IsFinite(_title.MaxWidth) && _title.MaxWidth > 0
                ? _title.MaxWidth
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
                VisualTreeHelper.GetDpi(_title).PixelsPerDip);
            return text.WidthIncludingTrailingWhitespace;
        }

        private void ApplyTooltip()
        {
            // With motion the scroll shows the whole title; without it the
            // tooltip is the only way to read the end (DESIGNGUIDE.md 8).
            _title.ToolTip = SystemParameters.ClientAreaAnimation ? null : _title.Text;
        }
    }
}
