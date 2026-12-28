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
/// A modal window over the main window (UI redo design 10): the connection form,
/// or any other form-like page such as Settings. Its content is a live element
/// re-parented in while the dialog is open, so every field and handler keeps
/// working; the main window is disabled while it shows (not ShowDialog, which
/// would nest a message loop under the connect flow's async code), unless the
/// caller passes <c>blocksOwner: false</c> (About), when it is only a window
/// over the main one. The caller
/// names the window's automation ids: <c>Id</c>, <c>IdTitle</c> and
/// <c>IdClose</c>.
/// </summary>
public partial class ModalDialog : Window
{
    private Window _owner;
    private readonly FrameworkElement _content;
    private string _contentTitle;
    private FrameworkElement? _page;
    private bool _closingForm;

    // How many of our dialogs hold this owner: the main window takes input
    // again only when the last one closes, not when the first does (vetting
    // J-2: Settings under a connection form).
    private static readonly ConditionalWeakTable<Window, StrongBox<int>> OpenModals = new();

    private bool _counted;

    // False for a box that only shows something (About): the main window keeps
    // taking input, and its lists keep their look (a disabled ListView is white).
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

    /// <summary>The ×, Escape or a body Cancel: the owner decides what the cancellation means.</summary>
    public event Action? Cancelled;

    /// <summary>A page asks to go back to the form (Escape); the form does not close.</summary>
    public event Action? PageBackRequested;

    /// <summary>What of the main window the dialog is centred over, kept inside the window; null is all of it.</summary>
    internal FrameworkElement? Over { get; init; }

    /// <summary>A key that has done its work, such as opening the dialog, may still be held: until another press its repeats do nothing.</summary>
    internal bool SkipsHeldKey { get; set; }

    /// <summary>The form's title changed while the dialog is open.</summary>
    public void SetTitle(string title)
    {
        _contentTitle = title;
        if (_page is null)
        {
            TitleText.Text = title;
        }
    }

    /// <summary>The page shown instead of the form, or null.</summary>
    public FrameworkElement? Page => _page;

    /// <summary>Shows a page of the form instead of the form (the forwards editor).</summary>
    public void ShowPage(FrameworkElement page, string title)
    {
        ArgumentNullException.ThrowIfNull(page);
        _page = page;
        ContentHost.Content = page;
        TitleText.Text = title;
        UpdateHeight();
        Center();
    }

    /// <summary>
    /// Another width for the dialog while it is open. With WindowChrome, WPF
    /// drops a width set while the height follows the content.
    /// </summary>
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
    /// Moves the dialog to <paramref name="owner"/> (one Settings dialog for
    /// every window, PLAN.md 7.2): releases the old owner if it was counted,
    /// moves the owner subscriptions, sets Owner and, when the dialog is shown,
    /// takes the new owner, centres and activates.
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

    /// <summary>Shows the modal form: the main window takes no input until it closes.</summary>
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

    /// <summary>
    /// Hides the form without closing it: the owner takes input again, and the
    /// owner handlers stay subscribed so <see cref="ShowOver"/> shows the same
    /// window and page again. Settings keeps its expensive window this way.
    /// </summary>
    public void HideForm()
    {
        if (_hidden || _closingForm)
        {
            return;
        }

        // The page stays attached: detaching it made every open lay it out
        // again. A suspension for a prompt ends with the hide, or the next
        // prompt would find the dialog "already suspended" and stay behind it.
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

    /// <summary>To the front with the keyboard, unless another of the app's windows is typed in: then just above its own one (PLAN.md 7.2).</summary>
    internal void ComeForward()
    {
        if (AppWindows.AnotherInFront(this))
        {
            Overlay.PlaceAboveApp(new WindowInteropHelper(this).Handle, new WindowInteropHelper(_owner).Handle);
            return;
        }

        _ = Activate();
    }

    /// <summary>Asks for a cancellation without closing; the owner closes it through <see cref="CloseForm"/>.</summary>
    public void RequestCancel()
    {
        if (!_closingForm)
        {
            Cancelled?.Invoke();
        }
    }

    /// <summary>Takes the form out and closes, enabling the owner again. No <see cref="Cancelled"/>.</summary>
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

        // Closes a tooltip still open on the form, which is in no window just now. The connection form goes back into
        // the main window, and at the next mouse move WPF would ask this window, closed by then, where the pointer
        // is: that ended the app (dotnet/wpf issue 11462).
        Mouse.Synchronize();
        Close();
        if (hadKeyboard && _owner.IsEnabled)
        {
            // Closed while it is in front, Windows would choose the next window: another of the app's, say.
            _owner.Activate();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closingForm)
        {
            // Alt+F4 and the window manager close it like the ×: the owner decides,
            // then calls CloseForm. After this: WPF lets no window close or hide
            // while it is closing, and the exception ended the app.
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
            // A drop-down that is open takes the Escape: it closes, and the
            // dialog and its unsaved edits stay (vetting J-1).
            if (CloseOpenDropDown(this))
            {
                // Held on, the same Escape would close the dialog as well.
                SkipsHeldKey = true;
                e.Handled = true;
                return;
            }

            e.Handled = true;
            if (_page is not null)
            {
                // Escape on a page goes back to the form; it never closes the dialog.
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
        // A hidden, cached dialog is not on screen: it re-centres when it is
        // shown again, not on every move of the owner (vetting J-6).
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

        // The form's own scroller must get a finite height under SizeToContent,
        // so a tall form scrolls inside the window rather than growing it.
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

    /// <summary>Centres the form over the owner, which it follows on resize and move.</summary>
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

    /// <summary>Where this length starts, centred on the middle but within these ends; the first end wins.</summary>
    internal static double Inside(double middle, double length, double from, double to) =>
        Math.Max(from, Math.Min(middle - (length / 2), to - length));

    /// <summary>The owner's real window rectangle in DIPs; Left/Top are wrong when it is maximized.</summary>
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
