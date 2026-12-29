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
    private void TabMenuJoin_Click(object sender, RoutedEventArgs e) => JoinAllTabs();

    private void TabMenuImport_Click(object sender, RoutedEventArgs e) => OpenImport();

    private void TabMenuExport_Click(object sender, RoutedEventArgs e) => OpenExport();

    /// <summary>In the order they came (PLAN.md 3.7). A tab waiting with its rdp login is left out, as it goes on with that.</summary>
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

    /// <summary>Takes the screen point in pixels.</summary>
    private void OpenTabMenuAt(Point screen)
    {
        if (FindResource("TabMenu") is not ContextMenu menu)
        {
            return;
        }

        // Relative to the menu button, so it counts as the button's menu (Settings, About).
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

    /// <summary>One menu per window: ▾ opens it for the active tab, a pill's right-click or menu key for that tab.</summary>
    private void TabMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            FillTabMenu(menu);
        }
    }

    /// <summary>The menu as <see cref="TabMenuRules"/> has it. The command list (PLAN.md 7) reads it without opening it.</summary>
    private void FillTabMenu(ContextMenu menu)
    {
        TabInfo? info = menu.PlacementTarget is FrameworkElement { DataContext: TabInfo fromPill }
            ? fromPill
            : _active is { } active && _infos.TryGetValue(active, out TabInfo? current) ? current : null;
        menu.DataContext = info;
        KeyMap keys = AppSettings.Current.KeyMap;
        TabMenuState state = MenuStateOf(info?.View, button: ReferenceEquals(menu.PlacementTarget, TabMenuButton));
        foreach (TabMenuRule rule in TabMenuRules.All)
        {
            if (TabItem(menu, rule.Id) is not MenuItem item)
            {
                continue;
            }

            item.Visibility = rule.Shown(state) ? Visibility.Visible : Visibility.Collapsed;
            if (rule.Key is { } key)
            {
                item.InputGestureText = keys.Text(key);
            }

            if (rule.Held is { } held)
            {
                SetTabItem(item, held(state));
            }

            if (rule.Ticked is { } ticked)
            {
                item.IsChecked = ticked(state);
            }
        }

        BuildSendCommandMenu(menu, info?.View as SessionView);
        FillLayoutItems(menu);
        FillReopenItems(menu);
        TidySeparators(menu);
    }

    private TabMenuState MenuStateOf(IAppTab? tab, bool button)
    {
        var state = new TabMenuState
        {
            Button = button,
            FileTab = tab is FileView,
            SendsToAll = _sendToAll,
            SeveralGroups = Layout.Groups.Count > 1,
            AnyToReconnect = ReconnectableTabs().Any(),
            AnySaveable = AppWindows.All.Any(window => window.CurrentRecord().Tabs.Count > 0),
            OtherTabs = AppWindows.All.Sum(window => window.Tabs.Count) > (_active is null ? 0 : 1),
            QuestionOpen = QuestionCardOpen,
        };
        return tab is not SessionView view ? state : state with
        {
            Tab = true,
            Rdp = view.IsRdp,
            Local = view.IsLocal,
            Connected = view.IsConnected,
            Connecting = view.IsConnecting,
            HasConnected = view.HasConnected,
            HasShell = view.HasShell,
            Terminal = view.TerminalShowing,
            Selection = view.TerminalHasSelection,
            CanScroll = view.CanScrollHistory,
            CanShareShell = view.CanShareShell,
            HasForwards = view.HasForwardsMenu,
            ForwardsOwner = view.IsSharedShell ? view.SharedForwardsOwner : null,
            CanInstallKey = view.CanInstallPublicKey,
            OffersToSavePassword = view.OffersToSavePassword,
            CanReconnect = view.CanReconnectFromTabMenu,
            AsksRdpLogin = view.AsksRdpLogin,
            AsksInTerminal = view.AsksInTerminal,
            FormShown = view.IsFormShown,
            Logging = view.IsLogging,
            LeftOut = view.LeftOut,
        };
    }

    /// <summary>Looks in submenus too.</summary>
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

    /// <summary><paramref name="why"/> greys the item and is its tooltip; null enables it.</summary>
    private static void SetTabItem(MenuItem item, string? why)
    {
        item.IsEnabled = why is null;
        item.ToolTip = why;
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
        SwitchSendToAll();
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

    /// <summary>Makes the menu's tab active first: a pill's menu can be another tab's.</summary>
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

    /// <summary>Null when the press is no tab menu command's key.</summary>
    private static KeyCommand? MenuCommandOf(KeyMap keys, KeyEventArgs e)
    {
        foreach (KeyCommand command in MenuCommands.Keys)
        {
            if (keys.Matches(command, e))
            {
                return command;
            }
        }

        return null;
    }

    /// <summary>The session's commands, the app's, then Edit Commands….</summary>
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

    /// <summary>
    /// What the keys of the menu's commands do, while their items can be used; those of a tab always get one. The other
    /// items' keys are handled in HandleAppKey or by the tab.
    /// </summary>
    private static readonly Dictionary<KeyCommand, Action<MainWindow, SessionView?>> MenuCommands = new()
    {
        [KeyCommand.SelectAll] = (_, view) => view!.SelectAllFromMenu(),
        [KeyCommand.MarkText] = (_, view) => view!.MarkText(),
        [KeyCommand.ArrangeTabs] = (window, _) => window.OpenArrangePicker(),
        [KeyCommand.Forwards] = (window, view) => window.OpenForwards(view!),
        [KeyCommand.Files] = (_, view) => OpenFiles(view!),
        [KeyCommand.LogToFile] = (_, view) => view!.ToggleLog(),
        [KeyCommand.ResetTerminal] = (_, view) => view!.ResetScreen(),
        [KeyCommand.EditSession] = (_, view) => view!.ShowForm(),
        [KeyCommand.InputToAllTabs] = (window, _) => window.SwitchSendToAll(),
        [KeyCommand.JoinAllTabs] = (window, _) => window.JoinAllTabs(),
        [KeyCommand.Settings] = (window, _) => window.OpenSettings(),
        [KeyCommand.FullScreen] = (window, _) =>
        {
            bool card = window.QuestionCardOpen;
            window.CloseDrawer(); // as opening the menu does
            if (card || !window.QuestionCardOpen) // a notice that waited behind the drawer is read first
            {
                window.EnterFullScreen();
            }
        },
        [KeyCommand.SendCommand] = (window, _) => window.OpenSendCommand(),
        [KeyCommand.ReopenClosed] = (window, _) => window.ReopenClosed(null),
        [KeyCommand.TabList] = (window, _) => window.OpenTabList(),
    };

    private void RunMenuCommand(KeyCommand command)
    {
        if (command == KeyCommand.FullScreen && _fullScreen)
        {
            LeaveFullScreen(); // the menu is not there then
        }
        else if (TabMenuRules.Of(command) is { } rule && rule.CanRun(MenuStateOf(_active, button: true)))
        {
            MenuCommands[command](this, _active as SessionView);
        }
    }

    /// <summary>Opens ≡ with Send Command ▸ open: the button has no ContextMenu of its own.</summary>
    private void OpenSendCommand()
    {
        if (FindResource("TabMenu") is not ContextMenu menu)
        {
            return;
        }

        menu.PlacementTarget = TabMenuButton;
        menu.Placement = PlacementMode.Bottom;
        _ = TabMenuButton.Focus(); // as a press on it does: see TabPill_ContextMenuOpening
        menu.IsOpen = true;
        if (TabItem(menu, "TabMenuSendCommand") is MenuItem send)
        {
            send.IsSubmenuOpen = true;
            send.UpdateLayout();
            _ = (send.Items[0] as MenuItem)?.Focus(); // the arrows and the letters are the submenu's
        }
    }
}
