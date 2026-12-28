using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

// Saved layouts, and the arrange picker.
public partial class MainWindow
{
    /// <summary>Replaces what is open with a saved layout (PLAN.md 4.5), with one question if anything would ask before closing.</summary>
    private void OpenLayout(SavedLayout layout)
    {
        CloseDrawer();
        LeaveFullScreen();
        int connected = Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null);
        int copies = OpenFileViews().Count(view => view.IsCopying);
        int edits = OpenFileViews().Sum(view => view.UnsentEditCount);
        if (CloseQuestions.ForLayout(connected, copies, layout.Name, edits, OpenFileViews().Sum(view => view.OpenEditCount)) is { } question)
        {
            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                // An editor may have saved meanwhile.
                OnYes = () => _ = OpenFileViews().Any(view => view.HasUnsentEdits) ? OpenLayoutWithSaveAsync(layout) : OpenLayoutAsync(layout),
                Source = QuestionSource.User,
                More = edits > 0 && OpenFileViews().Any(view => view.OffersCloseWithoutSaving)
                    ? [new QuestionChoice("Open Without Saving", () => _ = OpenLayoutWithoutSavingAsync(layout))]
                    : [],
            });
            return;
        }

        _ = OpenLayoutAsync(layout);
    }

    /// <summary>The file tabs, in the order they came to this window.</summary>
    private IEnumerable<FileView> OpenFileViews() => TabInfos.Select(info => info.View).OfType<FileView>();

    /// <summary>An edit left unsaved keeps the layout from opening.</summary>
    private async Task OpenLayoutWithSaveAsync(SavedLayout layout)
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            if (!await SaveFileEditsAsync())
            {
                return;
            }

            await OpenLayoutAsync(layout);
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    /// <summary>The unsent edits are kept as copies and listed for the next start, as at logoff.</summary>
    private async Task OpenLayoutWithoutSavingAsync(SavedLayout layout)
    {
        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            UnsentEditStore.Add(OpenFileViews().SelectMany(view => view.UnsentEdits));
            await OpenLayoutAsync(layout);
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
        }
        finally
        {
            _savingForWindow = false;
        }
    }

    /// <summary>If none of the layout's tabs could open, the drawer's message line says so.</summary>
    private async Task OpenLayoutAsync(SavedLayout layout)
    {
        SavedSessionLoadResult saved = SavedSessionStore.Shared.Read();
        if (saved.Error is not null && layout.Tabs.Tabs.Any(tab => tab.Session.Length > 0))
        {
            OpenLauncherOrDialog(); // the drawer says why
            return;
        }

        int build = ++_tabsBuild;
        foreach (IAppTab tab in Tabs.ToArray())
        {
            RemoveTab(tab);
        }

        CloseDrawer();
        int created = await OpenRecordedTabsAsync(
            layout.Tabs,
            saved.Sessions,
            [],
            fromLayout: true);
        if (created == 0 && build == _tabsBuild)
        {
            _drawerContent.Reload();
            OpenDrawer();
            SetDrawerOpen(true);
            _drawerContent.ShowStatus($"nothing in {layout.Name} could open");
            _drawerContent.FocusFilter();
        }
    }

    /// <summary>Arrange Tabs…: the layout picker under ≡ (PLAN.md 7).</summary>
    private void TabMenuArrange_Click(object sender, RoutedEventArgs e) => OpenArrangePicker();

    /// <summary>Save Layout… opens the drawer's name field with what tabs.json would record now.</summary>
    private void TabMenuSaveLayout_Click(object sender, RoutedEventArgs e)
    {
        LastTabsFile record = CurrentRecord();
        LeaveFullScreen();
        _drawerContent.Reload();
        OpenDrawer();
        SetDrawerOpen(true);
        _drawerContent.StartSaveLayout(record);
    }

    internal void OpenArrangePicker()
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        // Opened after the tab menu closes, so that cannot take the picker's capture. An outside click closes it;
        // Escape and arrows reach its first shape.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ArrangePopup.IsOpen = true;
            _ = ArrangeOneStrip.Focus();
        });
    }

    private void CloseArrangePicker()
    {
        ArrangePopup.IsOpen = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, KeyboardBackToTab);
    }

    /// <summary>Arranges every open tab, in reading order with the keyboard tab first.</summary>
    private void ApplyPreset(LayoutPreset preset)
    {
        ArrangePopup.IsOpen = false;
        if (_active is null || TryGroupOf(_active) is null)
        {
            return;
        }

        List<IAppTab> inOrder = [.. Layout.Groups.SelectMany(group => group.Tabs)];
        Layout.Apply(preset, inOrder, _active);
        SelectTab(_active);
        SyncGroups();
        RequestStripLayout();
        RecordTabs();
    }

    private void ArrangeOneStrip_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.OneStrip);

    private void ArrangeTwoColumns_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.TwoColumns);

    private void ArrangeThreeColumns_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.ThreeColumns);

    private void ArrangeTwoRows_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.TwoRows);

    private void ArrangeGrid_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.Grid);

    private void ArrangeBigAndTwo_Click(object sender, RoutedEventArgs e) => ApplyPreset(LayoutPreset.BigAndTwo);

    /// <summary>Null for other keys. The chords are modifiers alone, as Go to tab's (PLAN.md 5, 7).</summary>
    private static DropSide? ArrowSide(Key key) => key switch
    {
        Key.Left => DropSide.Left,
        Key.Right => DropSide.Right,
        Key.Up => DropSide.Top,
        Key.Down => DropSide.Bottom,
        _ => null,
    };

    /// <summary>Layouts ▸ lists the saved layouts after its line, each opening its layout (PLAN.md 4.5).</summary>
    private void FillLayoutItems(ContextMenu menu)
    {
        if (TabItem(menu, "TabMenuLayouts") is not MenuItem layouts)
        {
            return;
        }

        for (int i = layouts.Items.Count - 1; i >= 0; i--)
        {
            if (layouts.Items[i] is MenuItem { Tag: "layout" })
            {
                layouts.Items.RemoveAt(i);
            }
        }

        IReadOnlyList<SavedLayout> saved = new SavedLayouts().Read();
        if (saved.Count == 0)
        {
            layouts.Items.Add(new MenuItem { Header = "no saved layouts", Tag = "layout", IsEnabled = false });
            return;
        }

        foreach (SavedLayout layout in saved)
        {
            // An underscore in a name is text, not an access key.
            var item = new MenuItem { Header = layout.Name.Replace("_", "__", StringComparison.Ordinal), Tag = "layout" };
            item.Click += (_, _) => OpenLayout(layout);
            layouts.Items.Add(item);
        }
    }
}
