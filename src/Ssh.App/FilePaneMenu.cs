using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ssh.App;

/// <summary>The pane's ≡ menu: what has a key and stands nowhere else on the screen, with the key beside it (PLAN.md 7.1).</summary>
public partial class FilePane
{
    /// <summary>The ≡ menu or the drives' closed, maybe by a key that is still held.</summary>
    public event Action? MenuClosed;

    /// <summary>One of the pane's menus is open: the keys are the menu's.</summary>
    internal bool MenuIsOpen => PaneMenu.IsOpen || SideMenu.IsOpen || RowMenu.IsOpen;

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        KeepKeyboard(); // before the menu, as for the drives: the command line's window would take its keys
        PaneMenu.PlacementTarget = MenuButton;
        PaneMenu.Placement = PlacementMode.Custom;
        PaneMenu.CustomPopupPlacementCallback = PlacePaneMenu;
        PaneMenu.IsOpen = true;
    }

    /// <summary>Under the button, or over it where there is no room, and in line with its right edge.</summary>
    private static CustomPopupPlacement[] PlacePaneMenu(Size menu, Size button, Point offset) =>
    [
        new(new Point(button.Width - menu.Width, button.Height), PopupPrimaryAxis.Horizontal),
        new(new Point(button.Width - menu.Width, -menu.Height), PopupPrimaryAxis.Horizontal),
    ];

    private void PaneMenu_Opened(object sender, RoutedEventArgs e) => FillPaneMenu();

    /// <summary>
    /// The commands of both menus, the rows' first, each with its key and, greyed, why in its tooltip:
    /// for the list of all commands (PLAN.md 7), which runs one by its own click.
    /// </summary>
    internal IEnumerable<MenuItem> CommandItems()
    {
        FillRowMenu();
        FillPaneMenu();
        return RowMenu.Items.OfType<MenuItem>().Concat(PaneMenu.Items.OfType<MenuItem>()).Where(item => item.Tag is string);
    }

    private void FillPaneMenu()
    {
        bool drives = ShowsDrives;
        KeyMap keys = AppSettings.Current.KeyMap;
        foreach (MenuItem item in PaneMenu.Items.OfType<MenuItem>())
        {
            KeyCommand command = Enum.Parse<KeyCommand>((string)item.Tag);
            item.InputGestureText = keys.Text(command);
            item.IsEnabled = command switch
            {
                KeyCommand.FileCompare or KeyCommand.FileSearch or KeyCommand.FileSynchronise or
                    KeyCommand.FileMarkPattern or KeyCommand.FileUnmarkPattern or KeyCommand.FileInvertMarks => !drives,
                KeyCommand.FileOpenTerminal => Side is RemoteFiles,
                KeyCommand.FileBack => History.Beside(History.Current, back: true) is not null,
                KeyCommand.FileForward => History.Beside(History.Current, back: false) is not null,
                _ => true,
            };
            item.ToolTip = item.IsEnabled ? null : command switch
            {
                KeyCommand.FileOpenTerminal => "on the server's side",
                KeyCommand.FileBack or KeyCommand.FileForward => "no folder to go to",
                _ => "not among the drives",
            };
        }
    }

    private void PaneMenu_Closed(object sender, RoutedEventArgs e) => MenuClosed?.Invoke();

    private void PaneMenu_Click(object sender, RoutedEventArgs e)
    {
        PaneMenu.IsOpen = false;

        // On this pane, and the keyboard on its row: the command may take it further, to the filter's field.
        FocusRow();
        Activated?.Invoke(this);
        KeyRequested?.Invoke(Enum.Parse<KeyCommand>((string)((MenuItem)sender).Tag));
    }
}
