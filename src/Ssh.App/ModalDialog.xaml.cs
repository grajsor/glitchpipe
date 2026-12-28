using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// A modal window for the connection form or a page such as Settings. The content is re-parented in live, so fields and
/// handlers keep working. It disables the main window instead of using ShowDialog, which would nest a message loop
/// under the async connect. With <c>blocksOwner: false</c> (About) it disables nothing. Automation ids: <c>Id</c>,
/// <c>IdTitle</c>, <c>IdClose</c>.
/// </summary>
public partial class ModalDialog : Window
{
    private Window _owner;
    private readonly FrameworkElement _content;
    private string _contentTitle;
    private FrameworkElement? _page;
    private bool _closingForm;

    // The owner is enabled again only when its last dialog closes (Settings under a connection form).
    private static readonly ConditionalWeakTable<Window, StrongBox<int>> OpenModals = new();

    private bool _counted;

    // False for a show-only box (About): a disabled main window's lists turn white.
    private readonly bool _blocksOwner;

    private void TakeOwner()
    {
        if (!_blocksOwner)
        {
            return;
        }

        StrongBox<int> count = OpenModals.GetValue(_owner, static _ => new StrongBox<int>(0));
        if (!_counted)
        {
            count.Value++;
            _counted = true;
        }

        _owner.IsEnabled = false;
    }

    private void ReleaseOwner()
    {
        if (!_counted)
        {
            return;
        }

        bool wasActive = IsActive;
        _counted = false;
        if (OpenModals.TryGetValue(_owner, out StrongBox<int>? count))
        {
            count.Value = Math.Max(0, count.Value - 1);
            if (count.Value > 0)
            {
                return;
            }
        }

        _owner.IsEnabled = true;
        if (wasActive && _owner.IsEnabled) // a page that waited for this dialog has the window again by now
        {
            _owner.Activate();
        }
    }

    public ModalDialog(Window owner, FrameworkElement content, string title, string automationId, bool blocksOwner = true)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(automationId);
        _blocksOwner = blocksOwner;
        InitializeComponent();
        _owner = owner;
        _content = content;
        _contentTitle = title;
        Owner = owner;
        Width = FormMetrics.Width;
        TitleText.Text = title;
        AutomationProperties.SetName(this, title);
        AutomationProperties.SetAutomationId(this, automationId);
        AutomationProperties.SetAutomationId(TitleText, automationId + "Title");
        AutomationProperties.SetAutomationId(CloseButton, automationId + "Close");
        ContentHost.Content = content;
        owner.SizeChanged += OnOwnerChanged;
        owner.LocationChanged += OnOwnerChanged;
        Loaded += (_, _) =>
        {
            UpdateHeight();
            Center();
        };
        SizeChanged += (_, _) => Center();
        PreviewGotKeyboardFocus += (_, e) => _ = AppWindows.HoldFocus(this, e);
        Overlay.LettersOnlyWithAlt(this);
    }

    /// <summary>The ×, Escape or Cancel; the owner decides what it means.</summary>
    public event Action? Cancelled;

    /// <summary>A page asks to go back to the form (Escape), which stays open.</summary>
    public event Action? PageBackRequested;

    /// <summary>Centre over this part of the main window (null: all), staying inside the window.</summary>
    internal FrameworkElement? Over { get; init; }

    /// <summary>Ignore repeats of a still-held key, such as the one that opened the dialog, until another press.</summary>
    internal bool SkipsHeldKey { get; set; }

    public void SetTitle(string title)
    {
        _contentTitle = title;
        if (_page is null)
        {
            TitleText.Text = title;
        }
    }

    /// <summary>Null while the form shows.</summary>
    public FrameworkElement? Page => _page;

    /// <summary>Shows a page (the forwards editor) instead of the form.</summary>
    public void ShowPage(FrameworkElement page, string title)
    {
        ArgumentNullException.ThrowIfNull(page);
        _page = page;
        ContentHost.Content = page;
        TitleText.Text = title;
        UpdateHeight();
        Center();
    }

    /// <summary>With WindowChrome, WPF drops a width set while the height follows the content.</summary>
    public void SetWidth(double width)
    {
        SizeToContent = SizeToContent.Manual;
        Width = width;
        SizeToContent = SizeToContent.Height;
    }

    /// <summary>Puts the form back after a page.</summary>
    public void ShowForm()
    {
        if (_page is null)
        {
            return;
        }

        _page = null;
        ContentHost.Content = _content;
        TitleText.Text = _contentTitle;
        UpdateHeight();
        Center();
        Activate();
    }

    /// <summary>
    /// One Settings dialog serves every window (PLAN.md 7.2). A shown dialog releases the old owner and takes the new
    /// one.
    /// </summary>
    public void MoveTo(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (ReferenceEquals(_owner, owner))
        {
            return;
        }

        bool shown = IsVisible;
        if (_counted)
        {
            ReleaseOwner();
        }

        _owner.SizeChanged -= OnOwnerChanged;
        _owner.LocationChanged -= OnOwnerChanged;
        _owner = owner;
        Owner = owner;
        _owner.SizeChanged += OnOwnerChanged;
        _owner.LocationChanged += OnOwnerChanged;
        if (shown)
        {
            TakeOwner();
            Center();
            Activate();
        }
    }

    /// <summary>The main window takes no input until it closes.</summary>
    public void ShowOver()
    {
        _hidden = false;
        if (!ReferenceEquals(ContentHost.Content, _content))
        {
            ContentHost.Content = _content;
            TitleText.Text = _contentTitle;
        }

        TakeOwner();
        ShowActivated = !AppWindows.AnotherInFront(this);
        Show();
        UpdateHeight();
        Center();
        ComeForward();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, Center);
    }

    private bool _hidden;

    /// <summary>Hides without closing, so <see cref="ShowOver"/> reuses the window. Settings keeps its costly window this way.</summary>
    public void HideForm()
    {
        if (_hidden || _closingForm)
        {
            return;
        }

        // The content stays attached, or every open would lay it out again. A prompt's suspension ends too, or the next
        // prompt would stay behind the dialog.
        _hidden = true;
        _suspended = false;
        if (_page is not null)
        {
            _page = null;
            ContentHost.Content = _content;
            TitleText.Text = _contentTitle;
        }

        ReleaseOwner();
        Hide();
    }

    private bool _suspended;

    public bool IsSuspended => _suspended;

    /// <summary>Hides the modal while a header question/bar needs the main window, keeping the form.</summary>
    public void SuspendForPrompt()
    {
        if (_suspended || _closingForm)
        {
            return;
        }

        _suspended = true;
        ReleaseOwner();
        Hide();
    }

    /// <summary>Shows the modal again and re-disables the main window after the prompt.</summary>
    public void ResumeAfterPrompt()
    {
        if (!_suspended)
        {
            return;
        }

        _suspended = false;
        TakeOwner();
        ShowActivated = !AppWindows.AnotherInFront(this);
        Show();
        ComeForward();
    }

    /// <summary>Takes the keyboard, unless another app window is typed in: then only above its owner (PLAN.md 7.2).</summary>
    internal void ComeForward()
    {
        if (AppWindows.AnotherInFront(this))
        {
            Overlay.PlaceAboveApp(new WindowInteropHelper(this).Handle, new WindowInteropHelper(_owner).Handle);
            return;
        }

        _ = Activate();
    }

    /// <summary>Only asks: the owner closes it, through <see cref="CloseForm"/>.</summary>
    public void RequestCancel()
    {
        if (!_closingForm)
        {
            Cancelled?.Invoke();
        }
    }

    /// <summary>Closes without <see cref="Cancelled"/> and enables the owner.</summary>
    public void CloseForm()
    {
        if (_closingForm)
        {
            return;
        }

        _closingForm = true;
        _owner.SizeChanged -= OnOwnerChanged;
        _owner.LocationChanged -= OnOwnerChanged;
        _page = null;
        ContentHost.Content = null;
        bool hadKeyboard = IsActive;
        ReleaseOwner();

        // Closes an open tooltip on the now windowless form. Else WPF asks this closed window for the pointer at the
        // next move, which ended the app (dotnet/wpf issue 11462).
        Mouse.Synchronize();
        Close();
        if (hadKeyboard && _owner.IsEnabled)
        {
            // Else Windows picks the next window, perhaps another of the app's.
            _owner.Activate();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closingForm)
        {
            // Alt+F4 acts as ×. Cancel later: WPF cannot close or hide a closing window, and that ended the app.
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(RequestCancel);
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        ReleaseOwner();
        base.OnClosed(e);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        SkipsHeldKey &= e.IsRepeat;
        if (SkipsHeldKey)
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // An open drop-down takes the Escape, so the dialog and its unsaved edits stay.
            if (CloseOpenDropDown(this))
            {
                // Else holding Escape would close the dialog too.
                SkipsHeldKey = true;
                e.Handled = true;
                return;
            }

            e.Handled = true;
            if (_page is not null)
            {
                PageBackRequested?.Invoke();
                return;
            }

            RequestCancel();
        }
    }

    private static bool CloseOpenDropDown(DependencyObject node)
    {
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(node, i);
            if (child is ComboBox { IsDropDownOpen: true } combo)
            {
                combo.IsDropDownOpen = false;
                return true;
            }

            if (CloseOpenDropDown(child))
            {
                return true;
            }
        }

        return false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestCancel();

    private void Caption_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1)
        {
            DragMove();
        }
    }

    private void OnOwnerChanged(object? sender, EventArgs e)
    {
        // A hidden dialog re-centres when shown.
        if (_hidden)
        {
            return;
        }

        UpdateHeight();
        Center();
    }

    private void UpdateHeight()
    {
        double ownerHeight = OwnerRect().Height;
        MaxHeight = Math.Max(0, ownerHeight - 48);

        // The form needs a finite height, so a tall one scrolls instead of growing the window.
        const double caption = 36;
        const double verticalPadding = 12 + 16 + 2; // ContentHost margins and the 1 px border
        ContentHost.MaxHeight = Math.Max(0, ownerHeight - 48 - caption - verticalPadding);

        // A page that sizes its own scroller from its MaxHeight (SettingsPage.FitForm) reads this.
        _content.MaxHeight = ContentHost.MaxHeight;
        if (_page is not null)
        {
            _page.MaxHeight = ContentHost.MaxHeight;
        }
    }

    /// <summary>Also follows the owner's resize and move.</summary>
    private void Center()
    {
        if (!IsLoaded)
        {
            return;
        }

        double height = ActualHeight > 0 ? ActualHeight : Height;
        Rect owner = OwnerRect();
        if (Over is { IsVisible: true } part)
        {
            Matrix toDip = PresentationSource.FromVisual(part)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            Point middle = toDip.Transform(part.PointToScreen(new Point(part.ActualWidth / 2, part.ActualHeight / 2)));
            Left = Inside(middle.X, ActualWidth, owner.Left, owner.Right);
            Top = Inside(middle.Y, height, owner.Top, owner.Bottom);
            return;
        }

        Left = owner.Left + ((owner.Width - ActualWidth) / 2);
        Top = owner.Top + Math.Max(0, (owner.Height - height) / 2);
    }

    /// <summary>Start of a length centred on the middle within these ends; <paramref name="from"/> wins.</summary>
    internal static double Inside(double middle, double length, double from, double to) =>
        Math.Max(from, Math.Min(middle - (length / 2), to - length));

    /// <summary>In DIPs; Left/Top are wrong when maximized.</summary>
    private Rect OwnerRect()
    {
        IntPtr hwnd = new WindowInteropHelper(_owner).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out NativeRect native))
        {
            Matrix toDip = PresentationSource.FromVisual(_owner)?.CompositionTarget?.TransformFromDevice
                ?? Matrix.Identity;
            Point topLeft = toDip.Transform(new Point(native.Left, native.Top));
            Point bottomRight = toDip.Transform(new Point(native.Right, native.Bottom));
            return new Rect(topLeft, bottomRight);
        }

        return new Rect(_owner.Left, _owner.Top, _owner.ActualWidth, _owner.ActualHeight);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
}
