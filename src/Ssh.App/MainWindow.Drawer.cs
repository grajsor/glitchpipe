using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace Ssh.App;

// The saved sessions' drawer: its button, opening and closing, its place and width, and what its rows open or edit.
public partial class MainWindow
{
    // ---------------------------------------------------------------- drawer

    private void DrawerButton_Click(object sender, RoutedEventArgs e) => ToggleDrawer();

    /// <summary>The drawer's button and its key (Settings, Shift+Tab by default) toggle it (PLAN.md 4.2).</summary>
    private void ToggleDrawer()
    {
        if (_drawer.IsOpen)
        {
            _drawer.Close();
            return;
        }

        _drawerContent.Reload();
        LeaveFullScreen();
        OpenDrawer();
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    /// <summary>
    /// A new tab made by `+`, `Ctrl+Shift+T`, app start or closing the last tab
    /// opens the drawer as a launcher when there are saved sessions (PLAN.md 7);
    /// otherwise the form's host field has the focus.
    /// </summary>
    private void OpenDrawerLauncher(SessionView view)
    {
        _drawerContent.Reload();
        if (!_drawerContent.HasSessionsOrReason)
        {
            // Deferred: a tab never shown before has not been laid out yet.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, view.FocusTarget);
            return;
        }

        LeaveFullScreen();
        OpenDrawer(newTab: true);
        SetDrawerOpen(true);
        _drawerContent.FocusFilter();
    }

    private async void OpenSaved(SavedSession session)
    {
        CloseDrawer();
        await OpenSavedWhereItBelongsAsync(session, pending: null);
    }

    /// <summary>
    /// Enter on the drawer's filter with no matching session: a typed
    /// <c>user@host[:port]</c> opens as one command-line target does, in a new
    /// tab (PLAN.md 4.2). A refused target never reaches this: the drawer keeps
    /// it with its message.
    /// </summary>
    private void QuickConnect(CommandTarget target)
    {
        CloseDrawer();
        _ = OpenTargetsAsync([target]);
    }

    private void OpenSavedInNewTab(SavedSession session)
    {
        CloseDrawer();
        OpenInNewTab(session);
    }

    /// <summary>The drawer's local entry: a new tab runs the local program (PLAN.md 3.15).</summary>
    private async void OpenLocal()
    {
        CloseDrawer();
        if (AddTab() is { } view)
        {
            SelectTab(view);
            _ = await view.StartLocalTabAsync();
        }
    }

    /// <summary>
    /// A shell picked from the launch card's list (PLAN.md 3.15): saved as the
    /// local program, as the box saves it (its font is kept), and launched.
    /// </summary>
    private void PickLocalProgram(string program)
    {
        AppSettings before = AppSettings.Current;
        try
        {
            _ = AppSettings.Update(latest => latest with { LocalProgram = program }, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _drawerContent.ShowStatus($"settings could not be saved: {ex.Message}");
            return;
        }

        _drawerContent.RefreshLocalTip();
        AppSettings after = AppSettings.Current;
        SettingsChanged(before, after);

        OpenLocal();
    }

    /// <summary>
    /// The local program's box (PLAN.md 3.15): the local entry's Edit… and
    /// Edit Session… on a local tab. A running local tab keeps its program;
    /// the saved one is used at the next start or restart.
    /// </summary>
    private void EditLocalProgram()
    {
        LeaveFullScreen();
        if (_localProgramDialog is { } already)
        {
            already.Activate();
            return;
        }

        if (!CanOpenDialog())
        {
            BringForwardConnectionForm();
            return;
        }

        if (_settingsDialog is { } settings)
        {
            settings.Activate();
            return;
        }

        CloseDrawer();
        AppSettings before = AppSettings.Current;
        var content = new LocalProgramPage();
        var dialog = new ModalDialog(this, content, "local program", "LocalProgramDialog");
        content.CancelRequested += dialog.RequestCancel;
        content.Saved += closes =>
        {
            _drawerContent.RefreshLocalTip();

            // As Settings does on Save: every window's tabs take what changed (a local tab its font).
            AppSettings after = AppSettings.Current;
            SettingsChanged(before, after);

            before = after;
            if (closes)
            {
                CloseLocalProgram(dialog);
            }
        };
        dialog.Cancelled += () => CloseLocalProgram(dialog);
        _localProgramDialog = dialog;
        dialog.ShowOver();
    }

    /// <summary>Closes the local program's box; the keyboard goes back to the active tab.</summary>
    private void CloseLocalProgram(ModalDialog dialog)
    {
        if (!ReferenceEquals(_localProgramDialog, dialog))
        {
            return;
        }

        _localProgramDialog = null;
        dialog.CloseForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>Edit fills the pending dialog, filled in; it does not connect.</summary>
    private void EditSaved(SavedSession session)
    {
        LeaveFullScreen();
        CloseDrawer();
        OpenNewConnection(session);
    }

    /// <summary>New Session opens the dialog empty, in the drawer's folder.</summary>
    private void NewSessionHere(string folder)
    {
        CloseDrawer();
        _pendingView ??= NewPendingView();
        _pendingView.StartNewSession(folder);
    }

    /// <summary>Closing drawer never changes a session; the keyboard goes back to the tab.</summary>
    private void OnDrawerClosed()
    {
        DrawerTargetPopup.IsOpen = false;
        SetDrawerOpen(false);
        if (!_openingOverlay && WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }

        if (_drawerContent.IsKeyboardFocusWithin && !QuestionCardOpen)
        {
            _ = Focus(); // it slides out for a moment yet, and a tab that opens now may have the keyboard
        }
    }

    private void CloseDrawer()
    {
        if (_drawer.IsOpen)
        {
            _drawer.Close();
        }
    }

    /// <summary>
    /// Opens the drawer where the current keyboard group's next tab goes
    /// (PLAN.md 7, drawerPlacement), with its under-the-+ border and, over two
    /// groups, the full-height drawer's landing mark.
    /// </summary>
    /// <param name="newTab">
    /// A new tab's launcher (<c>+</c>, <c>Ctrl+Shift+T</c>) follows
    /// <c>drawerPlacement</c>; every other opening (the drawer button among
    /// them) is the classic full-height drawer with no mark (the user,
    /// 2026-12-16).
    /// </param>
    private void OpenDrawer(bool newTab = false)
    {
        DrawerPlacement placement = newTab ? AppSettings.Current.DrawerPlacement : DrawerPlacement.Window;
        _drawerPlacement = placement;
        (_, _, Rect target, _, bool multiple) = DrawerGeometry();
        _drawerContent.SetDropDown(placement == DrawerPlacement.Plus);
        if (newTab && placement == DrawerPlacement.Window && multiple)
        {
            ShowDrawerTarget(target);
        }
        else
        {
            DrawerTargetPopup.IsOpen = false;
        }

        _drawer.Open();
    }

    /// <summary>
    /// The keyboard group's content rectangle and its strip's <c>+</c> left,
    /// in ContentArea's coordinates; with one group or no keyboard tab the
    /// group is the whole content area.
    /// </summary>
    private (Rect Area, Rect Group, Rect GroupInGrid, double PlusLeft, bool Multiple) DrawerGeometry()
    {
        Rect area = new(0, 0, Math.Max(0, ContentArea.ActualWidth), Math.Max(0, ContentArea.ActualHeight));
        TabGroup<IAppTab>? keyboard = _active is null ? null : TryGroupOf(_active);
        bool multiple = Layout.Groups.Count > 1 && keyboard is not null;
        Rect group;
        Rect inGrid;
        if (multiple)
        {
            Rect rect = Layout.Arrange(ContentSize)[keyboard!];
            Rect content = rect.Top <= 0.5
                ? rect
                : new Rect(rect.X, rect.Y + TabLayout<IAppTab>.StripHeight, rect.Width, Math.Max(0, rect.Height - TabLayout<IAppTab>.StripHeight));
            inGrid = content;
            Point at = TabHostsGrid.TranslatePoint(new Point(content.X, content.Y), ContentArea);
            group = new Rect(at.X, at.Y, content.Width, content.Height);
        }
        else
        {
            group = area;
            inGrid = new Rect(0, 0, ContentSize.Width, ContentSize.Height);
        }

        TabGroup<IAppTab>? stripGroup = multiple ? keyboard : Layout.Groups.Count > 0 ? Layout.Groups[0] : null;
        double plusLeft = 0;
        if (stripGroup is not null && _strips.TryGetValue(stripGroup, out GroupStrip? strip))
        {
            plusLeft = strip.Plus.TranslatePoint(new Point(0, 0), ContentArea).X;
        }

        return (area, group, inGrid, plusLeft, multiple);
    }

    private (Rect Bounds, bool Slides, bool FitsContent) PlaceDrawer()
    {
        DrawerPlacement placement = _drawerPlacement;
        (Rect area, Rect group, _, double plusLeft, _) = DrawerGeometry();
        // Under the + the drawer sizes to its content; Bounds caps it at the
        // content area's bottom (the list scrolls inside). Other placements
        // still fill their group or the window.
        double desired = double.PositiveInfinity;
        Rect bounds = DrawerPlacing.Bounds(placement, area, group, plusLeft, desired);
        if (FocusTracePath is not null)
        {
            AppendKeyTrace(FocusTracePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:O} drawer-place {placement} desired={desired:F0} group={group} bounds={bounds}"));
        }

        return (bounds, placement != DrawerPlacement.Plus, placement == DrawerPlacement.Plus);
    }

    /// <summary>Draws the landing mark over the keyboard group's content, as the drop highlight does.</summary>
    private void ShowDrawerTarget(Rect rect)
    {
        DrawerTargetBox.Width = Math.Max(1, rect.Width);
        DrawerTargetBox.Height = Math.Max(1, rect.Height);
        Point screen = TabHostsGrid.PointToScreen(new Point(rect.X, rect.Y));
        double scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        DrawerTargetPopup.HorizontalOffset = screen.X / scale;
        DrawerTargetPopup.VerticalOffset = screen.Y / scale;
        DrawerTargetPopup.IsOpen = true;
    }

    private void SetDrawerOpen(bool open)
    {
        DrawerButton.Tag = open ? "on" : "off";
        AutomationProperties.SetItemStatus(DrawerButton, open ? "on" : "off");
    }

    /// <summary>
    /// A press on the drawer's button toggles the drawer itself, and a press on
    /// + while it is open keeps it open (+ opens the same launcher), rather than
    /// light-dismissing it: + used to start the slide-out and reopen the drawer
    /// in the middle of it, which left the drawer off its edge.
    /// </summary>
    private bool IsInsideDrawerToggle(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, DrawerButton) || _strips.Values.Any(strip => ReferenceEquals(current, strip.Plus)))
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    internal bool DrawerIsOpen => _drawer.IsOpen;

    private void ReopenDrawer(bool reload = true, bool newTab = false)
    {
        _openingOverlay = true;
        try
        {
            if (reload)
            {
                _drawerContent.Reload();
            }

            LeaveFullScreen();
            OpenDrawer(newTab);
            SetDrawerOpen(true);
            _drawerContent.FocusFilter();
        }
        finally
        {
            _openingOverlay = false;
        }
    }
}
