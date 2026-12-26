using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>The favourite folders' menu (PLAN.md 7.1).</summary>
public partial class FileView
{
    /// <summary>A longer path is cut in its middle.</summary>
    private const int FavouriteLength = 48;

    /// <summary>The menu opened last.</summary>
    private ContextMenu? _favourites;

    private void InitFavourites()
    {
        FavouriteFolders.Shared.Changed += ShowStars;
        ShowStars();
    }

    private void ShowStars()
    {
        ShowStar(LeftPane);
        ShowStar(RightPane);
    }

    private void ShowStar(FilePane pane) =>
        pane.ShowStar(FavouriteFolders.Shared.Contains(FavouriteServer(pane), pane.Folder));

    /// <summary>Whose favourites the pane's folder belongs to: the server, or null for this PC.</summary>
    private string? FavouriteServer(FilePane pane) => pane.Side is LocalFiles ? null : _files.Server;

    /// <summary>Opens the favourites under the pane's star.</summary>
    private void OpenFavourites(FilePane pane)
    {
        if (_disposed || _favourites is { IsOpen: true })
        {
            return;
        }

        // Before the menu, which gives the keyboard back to where it was: the command
        // line's window would take the menu's keys, and the other pane is not the one meant.
        pane.KeepKeyboard();
        if (FavouriteFolders.Shared.Reload() is { } notice)
        {
            ShowStatus(notice, "Warn");
        }

        var menu = new ContextMenu { MinWidth = 340, PlacementTarget = pane.StarButton, Placement = PlacementMode.Bottom };
        AutomationProperties.SetAutomationId(menu, "FavouritesMenu");
        AutomationProperties.SetName(menu, "favourite folders");
        FillFavourites(menu, pane);
        menu.PreviewKeyDown += (_, e) => FavouritesKey(menu, pane, e);
        menu.Closed += (_, _) =>
        {
            // Not when another tab took the keyboard, which closes the menu too.
            _closingKeyHeld = true;
            if (!_disposed && IsActive && !_viewerOpen)
            {
                pane.KeepKeyboard();
            }
        };
        _favourites = menu;
        menu.IsOpen = true;
    }

    /// <summary>The menu's lines, anew also while it is open.</summary>
    private void FillFavourites(ContextMenu menu, FilePane pane)
    {
        menu.Items.Clear();
        AddFavourites(menu, pane, "this PC", server: null);
        AddFavourites(menu, pane, _files.Name, _files.Server);
        bool any = menu.Items.Count > 0;
        if (any)
        {
            _ = menu.Items.Add(new Separator());
        }

        AddChange(menu, pane);
        if (any)
        {
            AddNote(menu, "Del removes the line you are on");
        }
    }

    /// <summary>One side's favourites under its name; nothing when it has none.</summary>
    private void AddFavourites(ContextMenu menu, FilePane pane, string name, string? server)
    {
        IReadOnlyList<string> folders = FavouriteFolders.Shared.Of(server);
        if (folders.Count == 0)
        {
            return;
        }

        if (menu.Items.Count > 0)
        {
            _ = menu.Items.Add(new Separator());
        }

        AddNote(menu, name);
        int number = menu.Items.OfType<MenuItem>().Count(item => item.IsEnabled);
        foreach (string folder in folders)
        {
            number++;
            string key = number <= 9 ? $"{number}" : string.Empty;
            AddItem(menu, pane, $"Favourite{number}", string.Empty, folder, key, () => _ = OpenFavouriteAsync(pane, server is null, folder))
                .Tag = new Favourite(server, folder);
        }
    }

    /// <summary>What Delete takes out on a favourite's line; a server of null means this PC.</summary>
    private sealed record Favourite(string? Server, string Folder);

    /// <summary>A line to read: disabled, so that neither the arrows nor the mouse stop on it, but not faded.</summary>
    private void AddNote(ContextMenu menu, string text)
    {
        var note = new MenuItem
        {
            Header = new TextBlock { Text = text, Style = (Style)FindResource("MenuNote") },
            IsEnabled = false,
            Opacity = 1,
        };
        AutomationProperties.SetName(note, text);
        _ = menu.Items.Add(note);
    }

    /// <summary>The last item: adds the pane's folder, or takes it out when it is a favourite.</summary>
    private void AddChange(ContextMenu menu, FilePane pane)
    {
        string? server = FavouriteServer(pane);
        string folder = pane.Folder;
        if (folder.Length == 0)
        {
            // The list of drives is no folder.
            AddItem(menu, pane, "FavouriteAdd", "Add ", "this folder", "A", () => { }).IsEnabled = false;
        }
        else if (FavouriteFolders.Shared.Contains(server, folder))
        {
            AddItem(menu, pane, "FavouriteRemove", "Remove ", folder, "R", () => ChangeFavourites(() => FavouriteFolders.Shared.Remove(server, folder)));
        }
        else
        {
            AddItem(menu, pane, "FavouriteAdd", "Add ", folder, "A", () => ChangeFavourites(() => FavouriteFolders.Shared.Add(server, folder)));
        }
    }

    private static MenuItem AddItem(ContextMenu menu, FilePane pane, string id, string verb, string folder, string key, Action pick)
    {
        string whole = FileWords.Visible(folder);
        string shown = FileText.Shortened(whole, FavouriteLength);
        var item = new MenuItem
        {
            // Add and Remove have their first letter as an access key; a folder's name has none, and keeps its _.
            Header = verb.Length > 0
                ? new AccessText { Text = "_" + verb + shown.Replace("_", "__", StringComparison.Ordinal), Margin = new Thickness(16, 0, 0, 0) }
                : new TextBlock { Text = shown, Margin = new Thickness(16, 0, 0, 0) },
            InputGestureText = key,
            ToolTip = shown == whole ? null : whole,
        };
        AutomationProperties.SetAutomationId(item, id);
        AutomationProperties.SetName(item, verb + whole);
        item.Click += (_, _) =>
        {
            menu.IsOpen = false;
            pane.KeepKeyboard();
            pick();
        };
        _ = menu.Items.Add(item);
        return item;
    }

    /// <summary>The items' keys, 1 to 9, A and R, pick them while the menu is open; Delete takes out the favourite it is on.</summary>
    private void FavouritesKey(ContextMenu menu, FilePane pane, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!IsHeld(e))
            {
                RemoveFavourite(menu, pane);
            }

            return;
        }

        string pressed = e.Key switch
        {
            >= Key.D1 and <= Key.D9 => $"{e.Key - Key.D0}",
            >= Key.NumPad1 and <= Key.NumPad9 => $"{e.Key - Key.NumPad0}",
            _ => e.Key.ToString(),
        };
        if (Keyboard.Modifiers == ModifierKeys.None &&
            menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.IsEnabled && item.InputGestureText == pressed) is { } picked)
        {
            e.Handled = true;
            picked.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, picked));
        }
    }

    /// <summary>Takes out the favourite the keyboard is on; the one that takes its place has the keyboard then.</summary>
    private void RemoveFavourite(ContextMenu menu, FilePane pane)
    {
        MenuItem[] Lines() => [.. menu.Items.OfType<MenuItem>().Where(item => item.Tag is Favourite)];
        int at = Array.FindIndex(Lines(), item => item.IsHighlighted);
        if (at < 0)
        {
            return;
        }

        var favourite = (Favourite)Lines()[at].Tag;
        ChangeFavourites(() => FavouriteFolders.Shared.Remove(favourite.Server, favourite.Folder));
        FillFavourites(menu, pane);
        menu.UpdateLayout();
        MenuItem[] left = Lines();
        if (!(left.Length > 0 ? left[Math.Min(at, left.Length - 1)] : menu.Items.OfType<MenuItem>().First()).Focus())
        {
            // The greyed Add of the list of drives: the menu keeps the keys, Escape among them.
            _ = menu.Focus();
        }
    }

    /// <summary>Shows a favourite in the pane; one that does not open leaves it as it was, and the status says why.</summary>
    private async Task OpenFavouriteAsync(FilePane pane, bool local, string folder)
    {
        if (IsSide(pane.Side, local) && FavouriteFolders.Same(local, pane.Folder, folder))
        {
            // Shown already: read again, which keeps the marks and gives up a folder on its way.
            _ = await pane.GoAsync(pane.Folder).ConfigureAwait(true);
            return;
        }

        _ = await ShowPlaceAsync(pane, local, folder).ConfigureAwait(true);
    }

    private void ChangeFavourites(Action change)
    {
        try
        {
            change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"could not save the favourites: {OneLine(ex.Message)}", "Bad");
        }
    }
}
