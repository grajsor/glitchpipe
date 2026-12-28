using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// Search Commands… (PLAN.md 7). Rows are read from the menus and the key table on every open, so a new menu item shows
/// up by itself.
/// </summary>
public partial class MainWindow
{
    private Overlay? _commandList;

    private void TabMenuSearchCommands_Click(object sender, RoutedEventArgs e) => OpenCommandList();

    private void OpenCommandList() => OpenList(() => new CommandList(CommandRows()), KeyCommand.SearchCommands);

    /// <summary><paramref name="own"/> is the key that opens this list, and closes it.</summary>
    private void OpenList(Func<CommandList> make, KeyCommand own)
    {
        if (QuestionCardOpen || TabsCovered)
        {
            return;
        }

        _openingOverlay = true;
        try
        {
            CloseDrawer();
            _forwardsCard?.Close();
            _updateCard?.Close();
            _commandList?.Close();
            if (QuestionCardOpen)
            {
                return; // it waited for the other list to close
            }

            LeaveFullScreen();
            CommandList content = make();
            content.Width = Math.Min(660, Math.Max(0, ContentArea.ActualWidth - 12));
            var card = new Overlay(this, ContentArea, content, OverlayKind.Card)
            {
                Shortcuts = e => HandleListKey(e, own),
                CardLeft = () => (ContentArea.ActualWidth - content.Width) / 2,
            };
            card.Closed += OnOverlayClosed;
            card.Closed += ShowCurrentQuestion;
            card.Closed += () => RememberCloseReason(card);
            card.Closed += () =>
            {
                if (ReferenceEquals(_commandList, card))
                {
                    _commandList = null;
                }
            };
            content.Chosen += row =>
            {
                // Close first: the command may move the keyboard on from the tab.
                card.Close();
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, row.Run);
            };
            _commandList = card;
            _ = TabMenuButton.Focus(); // a popup does not take Windows' keyboard, and while a terminal has it, WPF gives the terminal the arrows
            card.Open();
            content.FocusField();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    /// <summary>The window's keys work in the list too; one that did something closes it.</summary>
    private bool HandleListKey(KeyEventArgs e, KeyCommand own)
    {
        foreach (KeyCommand list in new[] { KeyCommand.SearchCommands, KeyCommand.TabList })
        {
            if (!AppSettings.Current.KeyMap.Matches(list, e))
            {
                continue;
            }

            if (!FileView.IsHeld(e))
            {
                if (list == own)
                {
                    _commandList?.Close();
                }
                else if (list == KeyCommand.TabList)
                {
                    OpenTabList();
                }
                else
                {
                    OpenCommandList();
                }
            }

            e.Handled = true;
            return true;
        }

        if (!HandleFormKey(e))
        {
            return false;
        }

        if (e.Key != Key.Escape)
        {
            _openingOverlay = true; // the drawer or a question may have the keyboard by now
            try
            {
                _commandList?.Close();
            }
            finally
            {
                _openingOverlay = false;
            }

            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, KeyboardBackToTab);
        }

        return true;
    }

    private List<CommandRow> CommandRows()
    {
        var rows = new List<CommandRow>();
        if (_active is FileView files)
        {
            AddFileRows(rows, files);
        }

        if (FindResource("TabMenu") is ContextMenu menu)
        {
            menu.PlacementTarget = TabMenuButton;
            FillTabMenu(menu);
            AddMenuRows(rows, menu, string.Empty, shown: true, held: null);
        }

        if (_active is not FileView)
        {
            rows.AddRange(KeyCommands.All.Where(info => info.Place == KeyPlace.FileTab).Select(info =>
                TableRow(info.Command, "in a file tab", () => { }) with { Path = "Files", Here = false }));
        }

        return rows;
    }

    /// <summary>
    /// Each item runs by its own click. <paramref name="held"/> says why the submenu is greyed, and so all that is in
    /// it.
    /// </summary>
    private void AddMenuRows(List<CommandRow> rows, ItemsControl parent, string path, bool shown, string? held)
    {
        foreach (MenuItem item in parent.Items.OfType<MenuItem>())
        {
            string id = AutomationProperties.GetAutomationId(item);
            rows.AddRange(KeysBefore(id).Select(KeyRow));
            if (id == "TabMenuSearchCommands" || item is { Tag: "layout", IsEnabled: false }) // itself, and the note "no saved layouts"
            {
                continue;
            }

            bool here = shown && item.Visibility == Visibility.Visible;
            string? why = held ?? (item.IsEnabled ? null : item.ToolTip as string ?? "not now");
            string name = item.Header is string header ? WithoutLetter(header) : string.Empty;
            if (item.HasItems)
            {
                AddMenuRows(rows, item, name, here, why);
                continue;
            }

            if ((_active as FileView)?.InViewer(id) is var (whyNot, run))
            {
                rows.Add(new CommandRow(name, path, item.InputGestureText, whyNot, run));
                continue;
            }

            string key = item.Tag is ClosedTime ? string.Empty : item.InputGestureText;
            rows.Add(new CommandRow(name, path, key, here ? why : Elsewhere(id), () => Click(item))
            {
                Here = here,
                On = here && item.IsChecked, // an item this tab does not have keeps the tick of the last tab that had it
                Below = item.Tag is (_, string), // a saved command and its text
            });
        }
    }

    /// <summary>The two menus' commands for the pane in use, then the keys that no menu has.</summary>
    private static void AddFileRows(List<CommandRow> rows, FileView files)
    {
        var inMenus = new HashSet<KeyCommand>();
        foreach (MenuItem item in files.CommandItems())
        {
            KeyCommand command = Enum.Parse<KeyCommand>((string)item.Tag);
            _ = inMenus.Add(command);
            string? why = files.CommandsHeld ?? (item.IsEnabled ? null : item.ToolTip as string ?? "not now");
            rows.Add(new CommandRow(WithoutLetter((string)item.Header), "Files", item.InputGestureText, why, () => Click(item))
            {
                Label = KeyCommands.Of(command).Label,
            });
        }

        rows.AddRange(KeyCommands.All
            .Where(info => info.Place == KeyPlace.FileTab && !inMenus.Contains(info.Command))
            .Select(info => TableRow(
                info.Command,
                files.CommandsHeld ?? (FileView.Runs(info.Command) ? null : PressItsKey(info.Command)),
                () => files.RunKey(info.Command)) with { Path = "Files" }));
    }

    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));

    /// <summary>The commands no menu has, each listed before the menu item nearest to it.</summary>
    private static KeyCommand[] KeysBefore(string id) => id switch
    {
        "TabMenuDuplicate" => [KeyCommand.NewTab],
        "TabMenuTerminal" =>
        [
            KeyCommand.NextTab, KeyCommand.PreviousTab, KeyCommand.MoveTabRight, KeyCommand.MoveTabLeft,
            KeyCommand.GoToTab, KeyCommand.FocusGroup, KeyCommand.MoveTabToGroup,
        ],
        "TabMenuAllTabs" => [KeyCommand.ZoomIn, KeyCommand.ZoomOut, KeyCommand.ZoomReset],
        "TabMenuSessions" => [KeyCommand.Sessions],
        _ => [],
    };

    private CommandRow KeyRow(KeyCommand command)
    {
        switch (command)
        {
            case KeyCommand.NewTab:
                return TableRow(command, null, () => OpenLauncherOrDialog(newTab: true));
            case KeyCommand.Sessions:
                return TableRow(command, null, ToggleDrawer);
            case KeyCommand.ZoomIn or KeyCommand.ZoomOut or KeyCommand.ZoomReset:
                SessionView? terminal = _active is SessionView { IsRdp: false, TerminalShowing: true } view ? view : null;
                int step = command switch { KeyCommand.ZoomIn => 1, KeyCommand.ZoomOut => -1, _ => 0 };
                return TableRow(command, terminal is null ? Elsewhere(string.Empty) : null, () => terminal?.Zoom(step)) with { Here = terminal is not null };
        }

        if (_active is null || TryGroupOf(_active) is not { } group)
        {
            return TableRow(command, "no tab is open", () => { }) with { Here = false };
        }

        int at = group.IndexOf(_active);
        string? alone = group.Tabs.Count < 2 ? "it is the only tab here" : null;
        return command switch
        {
            KeyCommand.NextTab => TableRow(command, alone, () => CycleTab(1)),
            KeyCommand.PreviousTab => TableRow(command, alone, () => CycleTab(-1)),
            KeyCommand.MoveTabLeft => TableRow(command, at > 0 ? null : "it is the first", () => MoveActiveTab(-1)),
            KeyCommand.MoveTabRight => TableRow(command, at < group.Tabs.Count - 1 ? null : "it is the last", () => MoveActiveTab(1)),
            _ => TableRow(command, PressItsKey(command), () => { }), // the key itself says which tab or group
        };
    }

    private static CommandRow TableRow(KeyCommand command, string? why, Action run) =>
        new(Titled(KeyCommands.Of(command).Label), string.Empty, AppSettings.Current.KeyMap.Text(command), why, run);

    private static string PressItsKey(KeyCommand command) =>
        AppSettings.Current.KeyMap[command].IsNone ? "it has no key" : "press its key";

    /// <summary>Says where a command this tab's menu lacks does work.</summary>
    private string Elsewhere(string id) => (id, _active) switch
    {
        ("TabMenuFullScreen", SessionView { IsRdp: true }) => "not connected",
        ("TabMenuFullScreen", _) => "in a remote desktop",
        ("TabMenuSavePassword", SessionView { IsRdp: false }) => "no password to save",
        (_, null) => "no tab is open",
        (_, SessionView { IsRdp: false, TerminalShowing: false }) => "no terminal yet",
        (_, SessionView { IsLocal: true }) => "in an SSH tab",
        _ => "in a terminal tab",
    };

    /// <summary>Removes the underscore that marks the access key.</summary>
    private static string WithoutLetter(string header)
    {
        int mark = header.Replace("__", "\0\0", StringComparison.Ordinal).IndexOf('_', StringComparison.Ordinal);
        return (mark < 0 ? header : header.Remove(mark, 1)).Replace("__", "_", StringComparison.Ordinal);
    }

    /// <summary>The Keyboard page's label as a menu would write it: <c>Go to Tab 1–9</c>.</summary>
    private static string Titled(string label)
    {
        string[] words = label.Split(' ');
        return string.Join(' ', words.Select((word, at) =>
            at > 0 && at < words.Length - 1 && word is "a" or "the" or "to" or "in" or "by" ? word
            : word[0] == '(' ? "(" + char.ToUpperInvariant(word[1]) + word[2..]
            : char.ToUpperInvariant(word[0]) + word[1..]));
    }
}
