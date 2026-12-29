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
        if (layout.Windows is not null)
        {
            OpenEveryWindow(layout);
            return;
        }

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

    /// <summary>Opens a layout of every window, asking once for everything it replaces (PLAN.md 4.5).</summary>
    // A fault here ends the app: going on half way could lose the rest of the tabs (PLAN.md, When the app fails).
    private async void OpenEveryWindow(SavedLayout layout)
    {
        while (!s_restoring.IsCompleted)
        {
            await s_restoring;
        }

        if (!AppWindows.All.Contains(this))
        {
            return;
        }

        if (_updating)
        {
            _ = Dispatcher.BeginInvoke(() => OpenUpdateCard(focus: false));
            return;
        }

        int connected = AppWindows.All.Sum(window => window.Tabs.OfType<SessionView>().Count(tab => tab.CloseQuestion is not null));
        int copies = AppWindows.All.Sum(window => window.OpenFileViews().Count(view => view.IsCopying));
        int edits = AppWindows.All.Sum(window => window.OpenFileViews().Sum(view => view.UnsentEditCount));
        int editing = AppWindows.All.Sum(window => window.OpenFileViews().Sum(view => view.OpenEditCount));
        if (CloseQuestions.ForLayout(connected, copies, layout.Name, edits, editing, AppWindows.All.Count) is { } question)
        {
            Ask(new Question
            {
                Text = question.Text,
                Action = question.Action,
                // An editor may have saved meanwhile.
                OnYes = () => OpenEveryWindowWithSave(layout),
                Source = QuestionSource.User,
                More = edits > 0 && AppWindows.All.Any(window => window.OpenFileViews().Any(view => view.OffersCloseWithoutSaving))
                    ? [new QuestionChoice("Open Without Saving", () => OpenEveryWindowWithoutSaving(layout))]
                    : [],
            });
            return;
        }

        OpenEveryWindowWithSave(layout);
    }

    // A fault here ends the app: going on half way could lose the rest of the tabs (PLAN.md, When the app fails).
    private async void OpenEveryWindowWithSave(SavedLayout layout)
    {
        if (!AppWindows.All.Contains(this))
        {
            return;
        }

        if (!s_restoring.IsCompleted || _updating)
        {
            OpenEveryWindow(layout);
            return;
        }

        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            // A copy: a window opened or closed while an upload or its question waits must not end the loop, or the app.
            foreach (MainWindow window in AppWindows.All.ToList())
            {
                if (!AppWindows.All.Contains(window))
                {
                    continue;
                }

                if (!await window.SaveFileEditsAsync())
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            CrashOnDispatcher(ex);
            return;
        }
        finally
        {
            _savingForWindow = false;
        }

        if (!AppWindows.All.Contains(this))
        {
            return;
        }

        if (!s_restoring.IsCompleted || _updating)
        {
            OpenEveryWindow(layout);
            return;
        }

        await OpenLayoutWindowsAsync(layout);
    }

    // A fault here ends the app: going on half way could lose the rest of the tabs (PLAN.md, When the app fails).
    private async void OpenEveryWindowWithoutSaving(SavedLayout layout)
    {
        if (!AppWindows.All.Contains(this))
        {
            return;
        }

        if (!s_restoring.IsCompleted || _updating)
        {
            OpenEveryWindow(layout);
            return;
        }

        if (_savingForWindow)
        {
            return;
        }

        _savingForWindow = true;
        try
        {
            foreach (MainWindow window in AppWindows.All)
            {
                window.SaveUnsentEdits();
            }
        }
        finally
        {
            _savingForWindow = false;
        }

        if (!AppWindows.All.Contains(this))
        {
            return;
        }

        if (!s_restoring.IsCompleted || _updating)
        {
            OpenEveryWindow(layout);
            return;
        }

        await OpenLayoutWindowsAsync(layout);
    }

    /// <summary>Closes every window's tabs, then restores the layout's windows without an await between the two.</summary>
    private async Task OpenLayoutWindowsAsync(SavedLayout layout)
    {
        SavedSessionLoadResult saved = SavedSessionStore.Shared.Read();
        if (saved.Error is not null && layout.AllTabs.Any(tab => tab.Session.Length > 0))
        {
            OpenLauncherOrDialog(); // the drawer says why
            return;
        }

        int build = ++_tabsBuild;
        foreach (IAppTab tab in Tabs.ToArray())
        {
            RemoveTab(tab);
        }

        foreach (MainWindow window in AppWindows.All.ToList())
        {
            if (ReferenceEquals(window, this))
            {
                continue;
            }

            foreach (IAppTab tab in window.Tabs.ToArray())
            {
                window.RemoveTab(tab);
            }

            window._closeConfirmed = true;
            window.Close();
        }

        CloseDrawer();
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task restored = RestoreWindowsAsync(layout.ToOpen()!, saved.Sessions, [], built: built, layout: true);
        _ = await Task.WhenAny(restored, built.Task);
        if (AppWindows.All.Contains(this) && Tabs.Count == 0 && build == _tabsBuild)
        {
            _drawerContent.Reload();
            OpenDrawer();
            SetDrawerOpen(true);
            _drawerContent.ShowStatus($"nothing in {layout.Name} could open");
            _drawerContent.FocusFilter();
        }

        await restored;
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

    /// <summary>Save Layout… opens the drawer's name field with every window's record.</summary>
    private void TabMenuSaveLayout_Click(object sender, RoutedEventArgs e)
    {
        LastWindowsFile record = OpenWindowsRecord();
        LeaveFullScreen();
        _drawerContent.Reload();
        OpenDrawer();
        SetDrawerOpen(true);
        _drawerContent.StartSaveLayout(record);
    }

    /// <summary>Every window with a tab to record, in open order; this window's index in it is the active one.</summary>
    private LastWindowsFile OpenWindowsRecord()
    {
        List<LastWindow> windows = [];
        int active = 0;
        foreach (MainWindow window in AppWindows.All)
        {
            LastTabsFile record = window.CurrentRecord();
            if (record.Tabs.Count == 0)
            {
                continue;
            }

            if (ReferenceEquals(window, this))
            {
                active = windows.Count;
            }

            windows.Add(new LastWindow(record, window.NormalPlacement));
        }

        return new LastWindowsFile(windows, active);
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
