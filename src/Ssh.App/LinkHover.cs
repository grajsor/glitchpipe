using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>The link under the pointer: which cell it is on, and the tip that says where the link goes.</summary>
internal sealed class LinkHover
{
    private readonly Popup _tip;
    private readonly TextBlock _tipText;
    private readonly FrameworkElement _host;
    private readonly Func<TerminalControl?> _terminal;
    private readonly TerminalCells _cells;

    // The window whose Deactivated handler hides the tip: a handler left behind keeps the view alive.
    private Window? _linkTipWindow;
    private readonly DispatcherTimer _linkTipTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private (int Column, int Row)? _hoverCell;
    private HoveredLink _hoverLink;
    private bool _hoverOpenable;
    private string? _hoverTipAddress;
    private IntPtr _hoverPoint;

    public LinkHover(Popup tip, TextBlock tipText, FrameworkElement host, Func<TerminalControl?> terminal, TerminalCells cells)
    {
        _tip = tip;
        _tipText = tipText;
        _host = host;
        _terminal = terminal;
        _cells = cells;
        _linkTipTimer.Tick += (_, _) => ShowTip();
    }

    public bool OverOpenable => _hoverLink != HoveredLink.None && _hoverOpenable;

    public void Clear()
    {
        if (_hoverCell is not null && _terminal() is { } control)
        {
            TerminalNative.ClearHoveredCell(control);
        }

        _hoverCell = null;
        _hoverLink = HoveredLink.None;
        _hoverOpenable = false;
        HideTip();
    }

    public void HideTip()
    {
        DetachLinkTipWindow();
        _linkTipTimer.Stop();
        _tip.IsOpen = false;
    }

    private void DetachLinkTipWindow()
    {
        if (_linkTipWindow is { } window)
        {
            window.Deactivated -= HideLinkTipOnDeactivated;
            _linkTipWindow = null;
        }
    }

    private void HideLinkTipOnDeactivated(object? sender, EventArgs e) => HideTip();

    private void ShowTip()
    {
        _linkTipTimer.Stop();
        if (_hoverLink != HoveredLink.Osc8 || !_hoverOpenable ||
            _hoverCell is not { } cell || _terminal() is not { } control)
        {
            return;
        }

        string? address = TerminalNative.HyperlinkAt(control, cell.Column, cell.Row);
        if (address is null || !LinkOpener.IsOpenable(address))
        {
            return;
        }

        // The link as the tip shows it: a program may have written another there since the pointer came.
        _hoverTipAddress = address;
        string text = $"{LinkOpener.Shown(address)} · Ctrl+click to open";
        _tipText.Text = text;
        AutomationProperties.SetName(_tipText, text);
        _tipText.Measure(new Size(560, double.PositiveInfinity));
        double scale = VisualTreeHelper.GetDpi(_host).DpiScaleX;
        double pointerX = (short)((long)_hoverPoint & 0xFFFF) / scale;
        double pointerY = (short)(((long)_hoverPoint >> 16) & 0xFFFF) / scale;
        double width = Math.Min(560, _tipText.DesiredSize.Width) + 16 + 2;
        double height = _tipText.DesiredSize.Height + 16 + 2;
        double left = Math.Clamp(pointerX, 0, Math.Max(0, _host.ActualWidth - width));

        // Never over the link's own row: the tip is a window and would take the mouse. 2 clear of it, since the tip's
        // size is rounded up to whole pixels.
        double below = pointerY + 20;
        double above = pointerY - 8;
        if (_cells.Pixels is { } size)
        {
            below = Math.Max(below, ((cell.Row + 1) * size.Height / scale) + 2);
            above = Math.Min(above, (cell.Row * size.Height / scale) - 2);
        }

        double top = below + height > _host.ActualHeight ? above - height : below;
        _tip.HorizontalOffset = left;
        _tip.VerticalOffset = Math.Max(0, top);
        _tip.IsOpen = true;
        DetachLinkTipWindow();
        _linkTipWindow = Window.GetWindow(_host);
        if (_linkTipWindow is { } window)
        {
            window.Deactivated -= HideLinkTipOnDeactivated;
            window.Deactivated += HideLinkTipOnDeactivated;
        }
    }

    /// <summary>The pointer moved. True when it came to another cell with a link, and Windows is to say when it leaves.</summary>
    public bool Follow(int column, int row, bool inGrid, IntPtr point, bool buttonHeld)
    {
        if (_terminal() is not { } control)
        {
            return false;
        }

        _hoverPoint = point;
        if (!inGrid)
        {
            Clear();
            return false;
        }

        if (_hoverCell == (column, row))
        {
            return false;
        }

        bool sameRow = _hoverCell?.Row == row;
        _hoverCell = (column, row);
        _hoverLink = TerminalNative.SetHoveredCell(control, column, row);
        string? address = _hoverLink == HoveredLink.None ? null : TerminalNative.HyperlinkAt(control, column, row);
        _hoverOpenable = LinkOpener.IsOpenable(address);

        // The tip belongs to the link, not the cell: it stays on the same link in the same row. On the link's
        // next row it would cover what is pointed at. With a button held the pointer selects: no tip.
        string? tip = _hoverLink == HoveredLink.Osc8 && _hoverOpenable ? address : null;
        if (tip is null || !sameRow || tip != _hoverTipAddress || !(_tip.IsOpen || _linkTipTimer.IsEnabled))
        {
            HideTip();
            if (tip is not null && !buttonHeld)
            {
                _linkTipTimer.Start();
            }
        }

        _hoverTipAddress = tip;
        return _hoverLink != HoveredLink.None;
    }
}
