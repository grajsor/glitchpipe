using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

// The tab menu: filling it, its items, and the commands sent from it.
public partial class MainWindow
{
    /// <summary>Sets one checkable item's state by the AutomationId its XAML carries.</summary>
    private static void SetTabItemCheck(ContextMenu menu, string automationId, bool isChecked)
    {
        if (TabItem(menu, automationId) is MenuItem item)
        {
            item.IsChecked = isChecked;
        }
    }

    private void TabMenuJoin_Click(object sender, RoutedEventArgs e) => JoinAllTabs();

    private void TabMenuImport_Click(object sender, RoutedEventArgs e) => OpenImport();

    private void TabMenuExport_Click(object sender, RoutedEventArgs e) => OpenExport();

    /// <summary>The window's tabs that show Reconnect (PLAN.md 3.7), in the order they came to it; one that waits with its rdp login goes on with that.</summary>
    private IEnumerable<SessionView> ReconnectableTabs() =>
        TabInfos.Select(info => info.View).OfType<SessionView>().Where(view => view.CanReconnect && !view.AsksRdpLogin);

    /// <summary>Reconnect All (PLAN.md 3.7): each such tab does what its own Reconnect does, those on the screen first.</summary>
    private void TabMenuReconnectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (SessionView view in ReconnectableTabs().OrderByDescending(view => view.IsShown).ToList())
        {
            view.ReconnectFromMenu();
        }
    }

    /// <summary>The tab menu, as the menu button opens it (the active tab, Settings and About), at a screen point in pixels.</summary>
    private void OpenTabMenuAt(Point screen)
    {
        if (FindResource("TabMenu") is not ContextMenu menu)
        {
            return;
        }

        // Placed relative to the menu button, so the menu is the button's own
        // (Settings and About), at the clicked point.
        Point offset = TabMenuButton.PointFromScreen(screen);
        menu.PlacementTarget = TabMenuButton;
        menu.Placement = PlacementMode.Relative;
        menu.HorizontalOffset = offset.X;
        menu.VerticalOffset = offset.Y;
        _ = TabMenuButton.Focus(); // as a press on it does: see TabPill_ContextMenuOpening
        menu.IsOpen = true;
    }

    private void TabMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (FindResource("TabMenu") is not ContextMenu menu)
        {
            return;
        }

        menu.PlacementTarget = TabMenuButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// The window's one tab menu, for the tab it was opened on: ▾ opens it for the
    /// active tab, a pill's right-click or menu key for that pill's tab.
    /// </summary>
    private void TabMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            FillTabMenu(menu);
        }
    }

    /// <summary>
    /// What the tab menu shows for its tab, and each greyed item's reason in its tooltip. The list
    /// of all commands (PLAN.md 7) reads the filled menu without opening it.
    /// </summary>
    private void FillTabMenu(ContextMenu menu)
    {
        TabInfo? info = menu.PlacementTarget is FrameworkElement { DataContext: TabInfo fromPill }
            ? fromPill
            : _active is { } active && _infos.TryGetValue(active, out TabInfo? current) ? current : null;
        menu.DataContext = info;
        KeyMap keys = AppSettings.Current.KeyMap;
        SetTabItemKey(menu, "TabMenuCopy", keys.Text(KeyCommand.Copy));
        SetTabItemKey(menu, "TabMenuPaste", keys.Text(KeyCommand.Paste));
        SetTabItemKey(menu, "TabMenuFind", keys.Text(KeyCommand.Find));
        SetTabItemKey(menu, "TabMenuDuplicate", keys.Text(KeyCommand.DuplicateTab));
        SetTabItemKey(menu, "TabMenuClose", keys.Text(KeyCommand.CloseTab));
        SetTabItemKey(menu, "TabMenuSelectAll", keys.Text(KeyCommand.SelectAll));
        SetTabItemKey(menu, "TabMenuMarkText", keys.Text(KeyCommand.MarkText));
        SetTabItemKey(menu, "TabMenuForwards", keys.Text(KeyCommand.Forwards));
        SetTabItemKey(menu, "TabMenuFiles", keys.Text(KeyCommand.Files));
        SetTabItemKey(menu, "TabMenuLog", keys.Text(KeyCommand.LogToFile));
        SetTabItemKey(menu, "TabMenuScrollUp", keys.Text(KeyCommand.ScrollPageUp));
        SetTabItemKey(menu, "TabMenuScrollDown", keys.Text(KeyCommand.ScrollPageDown));
        SetTabItemKey(menu, "TabMenuReset", keys.Text(KeyCommand.ResetTerminal));
        SetTabItemKey(menu, "TabMenuEditSession", keys.Text(KeyCommand.EditSession));
        SetTabItemKey(menu, "TabMenuSendInput", keys.Text(KeyCommand.InputToAllTabs));
        SetTabItemKey(menu, "TabMenuJoin", keys.Text(KeyCommand.JoinAllTabs));
        SetTabItemKey(menu, "TabMenuArrange", keys.Text(KeyCommand.ArrangeTabs));
        SetTabItemKey(menu, "TabMenuSearchCommands", keys.Text(KeyCommand.SearchCommands));
        SetTabItemKey(menu, "TabMenuNewWindow", keys.Text(KeyCommand.NewWindow));
        SetTabItemKey(menu, "TabMenuSettings", keys.Text(KeyCommand.Settings));
        SetTabItemKey(menu, "TabMenuFullScreen", keys.Text(KeyCommand.FullScreen));
        SetTabItemKey(menu, "TabMenuSendCommand", keys.Text(KeyCommand.SendCommand));
        SessionView? view = info?.View as SessionView;
        bool copy = view?.TerminalHasSelection == true;
        bool paste = view is { HasShell: true, TerminalShowing: true };
        bool selectAll = view?.TerminalShowing == true;
        bool find = view?.TerminalShowing == true;
        bool forwards = view?.HasForwardsMenu == true;
        bool sharedForwards = view?.IsSharedShell == true;
        bool local = view?.IsLocal == true;
        bool ssh = view is { IsRdp: false };
        bool sshNoLocal = ssh && !local;
        bool sendsInput = view is { HasShell: true };
        bool canLog = sendsInput;
        bool reset = view?.TerminalShowing == true;
        bool files = view is { CanShareShell: true, TerminalShowing: true };
        bool tab = view is not null;
        bool fileTab = info?.View is FileView;
        string noShell = local ? "the program has ended" : view?.IsConnected == true ? "this account has no shell" : "not connected";
        BuildSendCommandMenu(menu, view);
        bool menuButton = ReferenceEquals(menu.PlacementTarget, TabMenuButton);
        // Join All Tabs joins groups: with one group it is greyed (rule 11).
        SetTabItem(menu, "TabMenuJoin", Layout.Groups.Count > 1, "already together");
        SetTabItem(menu, "TabMenuReconnectAll", ReconnectableTabs().Any(), "nothing to reconnect");
        SetTabItem(menu, "TabMenuSearchCommands", !QuestionCardOpen, "answer the question first");
        if (fileTab)
        {
            // A file tab's own menu has only what applies to it; ≡ also has what acts on the window (PLAN.md 7.1).
            ShowTabItem(menu, "TabMenuCopy", false);
            ShowTabItem(menu, "TabMenuPaste", false);
            ShowTabItem(menu, "TabMenuSelectAll", false);
            ShowTabItem(menu, "TabMenuMarkText", false);
            ShowTabItem(menu, "TabMenuFind", false);
            ShowTabItem(menu, "TabMenuForwards", false);
            ShowTabItem(menu, "TabMenuFiles", false);
            ShowTabItem(menu, "TabMenuInstallKey", false);
            ShowTabItem(menu, "TabMenuSavePassword", false);
            ShowTabItem(menu, "TabMenuLog", false);
            ShowTabItem(menu, "TabMenuScrollUp", false);
            ShowTabItem(menu, "TabMenuScrollDown", false);
            ShowTabItem(menu, "TabMenuReset", false);
            ShowTabItem(menu, "TabMenuDuplicate", false);
            ShowTabItem(menu, "TabMenuReconnect", false);
            ShowTabItem(menu, "TabMenuEditSession", false);
            ShowTabItem(menu, "TabMenuFullScreen", false);
            ShowTabItem(menu, "TabMenuSendCommand", false);
            ShowTabItem(menu, "TabMenuSendInput", false);
            ShowTabItem(menu, "TabMenuJoin", menuButton);
            ShowTabItem(menu, "TabMenuReconnectAll", menuButton);
            ShowTabItem(menu, "TabMenuArrange", menuButton);
            ShowTabItem(menu, "TabMenuSaveLayout", false);
            ShowTabItem(menu, "TabMenuLeaveOut", false);
            ShowTabItem(menu, "TabMenuClose", true);
            ShowTabItem(menu, "TabMenuTerminal", false);
            ShowTabItem(menu, "TabMenuAllTabs", menuButton);
            ShowTabItem(menu, "TabMenuLayouts", menuButton);
            ShowTabItem(menu, "TabMenuSessions", menuButton);
            ShowTabItem(menu, "TabMenuSearchCommands", menuButton);
            ShowTabItem(menu, "TabMenuNewWindow", menuButton);
            ShowTabItem(menu, "TabMenuSettings", menuButton);
            ShowTabItem(menu, "TabMenuAbout", menuButton);
            ShowTabItem(menu, "TabMenuExit", menuButton);
            FillLayoutItems(menu);
            TidySeparators(menu);
            return;
        }

        ShowTabItem(menu, "TabMenuCopy", ssh);
        SetTabItem(menu, "TabMenuCopy", copy, "nothing selected");
        ShowTabItem(menu, "TabMenuPaste", ssh);
        SetTabItem(menu, "TabMenuPaste", paste, noShell);
        ShowTabItem(menu, "TabMenuSelectAll", ssh && selectAll);
        ShowTabItem(menu, "TabMenuMarkText", ssh && selectAll);
        ShowTabItem(menu, "TabMenuFind", ssh && find);
        ShowTabItem(menu, "TabMenuForwards", sshNoLocal);
        SetTabItem(menu, "TabMenuForwards", forwards, sharedForwards ? view!.SharedForwardsOwner : "not connected");
        ShowTabItem(menu, "TabMenuFiles", sshNoLocal);
        SetTabItem(menu, "TabMenuFiles", files, "not connected");
        ShowTabItem(menu, "TabMenuInstallKey", sshNoLocal);
        SetTabItem(menu, "TabMenuInstallKey", view?.CanInstallPublicKey == true, noShell);
        ShowTabItem(menu, "TabMenuSavePassword", view?.OffersToSavePassword == true);
        ShowTabItem(menu, "TabMenuLog", ssh);
        SetTabItem(menu, "TabMenuLog", canLog, noShell);
        SetTabItemCheck(menu, "TabMenuLog", view?.IsLogging == true);
        ShowTabItem(menu, "TabMenuScrollUp", ssh && reset);
        SetTabItem(menu, "TabMenuScrollUp", view?.CanScrollHistory == true, "a program has the whole screen");
        ShowTabItem(menu, "TabMenuScrollDown", ssh && reset);
        SetTabItem(menu, "TabMenuScrollDown", view?.CanScrollHistory == true, "a program has the whole screen");
        ShowTabItem(menu, "TabMenuReset", ssh && reset);
        ShowTabItem(menu, "TabMenuDuplicate", tab);
        ShowTabItem(menu, "TabMenuReconnect", tab && !local);
        SetTabItem(menu, "TabMenuReconnect", view?.CanReconnectFromTabMenu == true, view switch
        {
            { IsConnecting: true } => "it is connecting",
            { AsksRdpLogin: true } => "it asks for its login",
            { IsFormShown: true } => "its form is open",
            _ => "not now",
        });
        ShowTabItem(menu, "TabMenuEditSession", tab);
        ShowTabItem(menu, "TabMenuFullScreen", view is { IsRdp: true, IsConnected: true });
        ShowTabItem(menu, "TabMenuSendCommand", view is { IsRdp: false });
        SetTabItem(menu, "TabMenuSendCommand", sendsInput, noShell);
        SetTabItem(menu, "TabMenuEditSession", view is not null && !(view.IsConnecting && !view.HasConnected), "it is connecting");
        ShowTabItem(menu, "TabMenuSendInput", sshNoLocal);
        SetTabItem(menu, "TabMenuSendInput", sendsInput, noShell);
        ShowTabItem(menu, "TabMenuJoin", tab);
        ShowTabItem(menu, "TabMenuReconnectAll", tab);
        ShowTabItem(menu, "TabMenuArrange", tab);
        SetTabItem(menu, "TabMenuArrange", tab, null);
        // Save Layout… needs a tab whose place and session can be recorded; a
        // file tab's menu above has already hidden it (PLAN.md 4.5).
        ShowTabItem(menu, "TabMenuSaveLayout", tab);
        SetTabItem(menu, "TabMenuSaveLayout", CurrentRecord().Tabs.Count > 0, "no tab can be saved");
        SetTabItemCheck(menu, "TabMenuSendInput", _sendToAll);
        ShowTabItem(menu, "TabMenuLeaveOut", sshNoLocal);
        SetTabItem(menu, "TabMenuLeaveOut", sendsInput && _sendToAll, sendsInput ? "not sending to all tabs" : noShell);
        SetTabItemCheck(menu, "TabMenuLeaveOut", view?.LeftOut == true);
        ShowTabItem(menu, "TabMenuClose", tab);
        ShowTabItem(menu, "TabMenuTerminal", ssh);
        ShowTabItem(menu, "TabMenuAllTabs", tab);
        ShowTabItem(menu, "TabMenuLayouts", tab || menuButton);
        ShowTabItem(menu, "TabMenuSessions", menuButton);
        ShowTabItem(menu, "TabMenuSearchCommands", menuButton);
        ShowTabItem(menu, "TabMenuNewWindow", menuButton);
        ShowTabItem(menu, "TabMenuSettings", menuButton);
        ShowTabItem(menu, "TabMenuAbout", menuButton);
        ShowTabItem(menu, "TabMenuExit", menuButton);
        FillLayoutItems(menu);
        TidySeparators(menu);
    }

    /// <summary>An item of the tab menu by its AutomationId, in a submenu too.</summary>
    private static FrameworkElement? TabItem(ItemsControl items, string automationId)
    {
        foreach (object entry in items.Items)
        {
            if (entry is FrameworkElement element && AutomationProperties.GetAutomationId(element) == automationId)
            {
                return element;
            }

            if (entry is MenuItem { HasItems: true } parent && TabItem(parent, automationId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>A separator shows only between two visible items, never two in a row.</summary>
    private static void TidySeparators(ItemsControl items)
    {
        Separator? pending = null;
        bool before = false;
        foreach (object entry in items.Items)
        {
            if (entry is Separator separator)
            {
                separator.Visibility = Visibility.Collapsed;
                if (before)
                {
                    pending = separator;
                }

                continue;
            }

            if (entry is UIElement { Visibility: Visibility.Visible })
            {
                if (pending is not null)
                {
                    pending.Visibility = Visibility.Visible;
                    pending = null;
                }

                before = true;
                if (entry is MenuItem { HasItems: true } submenu)
                {
                    TidySeparators(submenu);
                }
            }
        }
    }

    /// <summary>Shows or hides one item of the shared menu by the AutomationId its XAML carries.</summary>
    private static void ShowTabItem(ContextMenu menu, string automationId, bool visible)
    {
        if (TabItem(menu, automationId) is { } element)
        {
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>One item's key text, from the Keyboard page (PLAN.md 5).</summary>
    private static void SetTabItemKey(ContextMenu menu, string automationId, string key)
    {
        if (TabItem(menu, automationId) is MenuItem item)
        {
            item.InputGestureText = key;
        }
    }

    /// <summary>Enables or disables one item; a disabled one has the reason in its tooltip.</summary>
    private static void SetTabItem(ContextMenu menu, string automationId, bool enabled, string? why)
    {
        if (TabItem(menu, automationId) is MenuItem item)
        {
            item.IsEnabled = enabled;
            item.ToolTip = enabled ? null : why;
        }
    }

    private void TabMenu_Closed(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Keyboard.FocusedElement is Button pill && AutomationProperties.GetAutomationId(pill) == "TabPill")
            {
                KeyboardBackToTab(); // the menu key on a pill: Escape goes back to the tab, not to the pill
                return;
            }

            GiveTabKeyboard();
        });

    private void TabMenu_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (sender is ContextMenu menu)
        {
            menu.IsOpen = false; // its Closed says who has the keyboard then
        }

        e.Handled = true;
    }

    private void TabMenuCopy_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.CopySelectionFromMenu();

    private void TabMenuPaste_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.PasteFromMenu();

    private void TabMenuSelectAll_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.SelectAllFromMenu();

    private void TabMenuMarkText_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.MarkText();

    private void TabMenuFind_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.OpenFind();

    private void TabMenuForwards_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { HasForwardsMenu: true } view)
        {
            OpenForwards(view);
        }
    }

    private void TabMenuScrollUp_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ScrollPage(up: true);

    private void TabMenuScrollDown_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ScrollPage(up: false);

    private void TabMenuReset_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ResetScreen();

    private void TabMenuLog_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.ToggleLog();

    private void TabMenuSendInput_Click(object sender, RoutedEventArgs e)
    {
        _sendToAll = !_sendToAll;
        RecomputeInputTargets();
    }

    /// <summary>
    /// The pill's input mark (PLAN.md 5): a click leaves that tab out of the
    /// input sent to all tabs, or takes it back, without selecting the tab.
    /// </summary>
    private void TabInputToggle_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // not a click on the pill itself
        if (sender is FrameworkElement { DataContext: TabInfo { View: SessionView view } })
        {
            view.LeftOut = !view.LeftOut;
            RecomputeInputTargets();
        }
    }

    private void TabMenuLeaveOut_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            view.LeftOut = !view.LeftOut;
            RecomputeInputTargets();
        }
    }

    /// <summary>
    /// The menu's tab, made active first: the items about what a tab shows act on
    /// the tab the menu came from, and a pill's menu can come from a tab that is
    /// not the active one (spec 5).
    /// </summary>
    private SessionView? ActivateFromMenu(object sender)
    {
        SessionView? view = ViewFromMenu(sender);
        if (view is not null && !ReferenceEquals(view, _active))
        {
            SelectTab(view);
        }

        return view;
    }

    private static IAppTab? TabFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        DependencyObject? owner = item.Parent;
        while (owner is MenuItem parentItem)
        {
            owner = parentItem.Parent;
        }

        if (owner is ContextMenu { PlacementTarget: FrameworkElement target } &&
            target.DataContext is TabInfo fromTarget)
        {
            return fromTarget.View;
        }

        return (item.DataContext as TabInfo)?.View;
    }

    private static SessionView? ViewFromMenu(object sender) => TabFromMenu(sender) as SessionView;

    /// <summary>Install Public Key… (PLAN.md 2.3): the install box for the menu's tab.</summary>
    private void TabMenuInstallKey_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } terminal)
        {
            terminal.InstallPublicKeyFromMenu();
        }
    }

    /// <summary>Save Password (PLAN.md 2.4): the save offer's own Save, for the menu's tab.</summary>
    private void TabMenuSavePassword_Click(object sender, RoutedEventArgs e) => ActivateFromMenu(sender)?.SavePasswordFromMenu();

    /// <summary>Shows a tab in whichever window has it, and gives it the keyboard.</summary>
    internal static void GoTo(IAppTab tab)
    {
        if (AppWindows.Holding(tab) is { } window)
        {
            window.BringForward();
            window.SelectTab(tab);
        }
    }

    private void CloseTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (TabFromMenu(sender) is { } view)
        {
            CloseTab(view);
        }
    }

    private void DuplicateTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            DuplicateTab(view);
        }
    }

    private void TabMenuReconnect_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } view)
        {
            view.ReconnectFromTabMenu();
        }
    }

    private void EditSessionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ActivateFromMenu(sender) is { } view)
        {
            view.ShowForm();
        }
    }

    /// <summary>The tab menu command whose key this press is; null for none.</summary>
    private static KeyCommand? MenuCommandOf(KeyMap keys, KeyEventArgs e)
    {
        foreach (KeyCommand command in MenuCommands)
        {
            if (keys.Matches(command, e))
            {
                return command;
            }
        }

        return null;
    }

    /// <summary>The tab menu's Send Command submenu: the session's, then the app's, then Edit Commands….</summary>
    private void BuildSendCommandMenu(ContextMenu menu, SessionView? view)
    {
        if (TabItem(menu, "TabMenuSendCommand") is not MenuItem parent)
        {
            return;
        }

        parent.Items.Clear();
        AppSettings current = AppSettings.Current;
        _ = SavedCommands.TryParse(current.Commands, out IReadOnlyList<SavedCommand> app, out _);
        IReadOnlyList<SavedCommand> all = view is null ? app : SavedCommands.Merge(view.SavedCommandList, app);
        foreach (SavedCommand command in all)
        {
            var item = new MenuItem { Header = command.Name.Replace("_", "__", StringComparison.Ordinal), Tag = (view, command.Text) };
            item.Click += SendCommandMenu_Click;
            _ = parent.Items.Add(item);
        }

        if (all.Count > 0)
        {
            _ = parent.Items.Add(new Separator());
        }

        var edit = new MenuItem { Header = "_Edit Commands…" };
        edit.Click += (_, _) => OpenSettings(SettingsPage.CommandsPage);
        _ = parent.Items.Add(edit);
    }

    private void SendCommandMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: (SessionView view, string text) })
        {
            view.SendSavedCommand(text);
        }
    }

    /// <summary>What the tab menu's item does for the active tab, under the condition that enables it there.</summary>
    private void RunMenuCommand(KeyCommand command)
    {
        switch (command)
        {
            case KeyCommand.SelectAll when _active is SessionView { IsRdp: false, TerminalShowing: true } view:
                view.SelectAllFromMenu();
                break;
            case KeyCommand.MarkText when _active is SessionView { IsRdp: false, TerminalShowing: true } view:
                view.MarkText();
                break;
            case KeyCommand.ArrangeTabs when _active is not null:
                OpenArrangePicker();
                break;
            case KeyCommand.Forwards when _active is SessionView { IsRdp: false, HasForwardsMenu: true } view:
                OpenForwards(view);
                break;
            case KeyCommand.Files when _active is SessionView { IsRdp: false, CanShareShell: true, TerminalShowing: true } view:
                OpenFiles(view);
                break;
            case KeyCommand.LogToFile when _active is SessionView { HasShell: true } view:
                view.ToggleLog();
                break;
            case KeyCommand.ResetTerminal when _active is SessionView { IsRdp: false, TerminalShowing: true } view:
                view.ResetScreen();
                break;
            case KeyCommand.EditSession when _active is SessionView view && !(view.IsConnecting && !view.HasConnected):
                view.ShowForm();
                break;
            case KeyCommand.InputToAllTabs when _active is SessionView { IsLocal: false, HasShell: true }:
                _sendToAll = !_sendToAll;
                RecomputeInputTargets();
                break;
            case KeyCommand.JoinAllTabs:
                JoinAllTabs(); // does nothing with one group
                break;
            case KeyCommand.Settings:
                OpenSettings();
                break;
            case KeyCommand.FullScreen:
                ToggleFullScreen();
                break;
            case KeyCommand.SendCommand when _active is SessionView { HasShell: true }:
                // The button has no ContextMenu of its own: the menu is the
                // window's resource, opened here as the button's click does,
                // and then its Send Command submenu (vetting B-4).
                if (FindResource("TabMenu") is ContextMenu sendMenu)
                {
                    sendMenu.PlacementTarget = TabMenuButton;
                    sendMenu.Placement = PlacementMode.Bottom;
                    _ = TabMenuButton.Focus(); // as a press on it does: see TabPill_ContextMenuOpening
                    sendMenu.IsOpen = true;
                    if (sendMenu.Items.OfType<MenuItem>()
                        .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "TabMenuSendCommand") is { } send)
                    {
                        send.IsSubmenuOpen = true;
                        send.UpdateLayout();
                        _ = (send.Items[0] as MenuItem)?.Focus(); // the arrows and the letters are the submenu's
                    }
                }

                break;
        }
    }
}
