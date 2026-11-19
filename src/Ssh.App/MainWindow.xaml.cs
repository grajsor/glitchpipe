using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

public partial class MainWindow : Window
{
    private const string MaximizeGlyphData = "M1,1 L9,1 L9,9 L1,9 Z";
    private const string RestoreGlyphData = "M3,1 L9,1 L9,7 M1,3 L7,3 L7,9 L1,9 Z";

    private SessionView? _active;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        AddTab(focusTarget: true);
    }

    public ObservableCollection<SessionView> Tabs { get; } = [];

    public ObservableCollection<TabInfo> TabInfos { get; } = [];

    private SessionView AddTab(string? target = null, bool focusTarget = false)
    {
        var view = new SessionView();
        view.TabKeyPressed += OnTabKeyPressed;
        if (!string.IsNullOrWhiteSpace(target))
        {
            view.SetTarget(target);
        }

        Tabs.Add(view);
        TabInfos.Add(new TabInfo(view));
        TabHostsGrid.Children.Add(view);
        SelectTab(view);

        if (focusTarget)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, view.FocusTarget);
        }

        return view;
    }

    private void SelectTab(SessionView view)
    {
        foreach (SessionView tab in Tabs)
        {
            tab.IsActive = ReferenceEquals(tab, view);
            tab.Visibility = tab.IsActive ? Visibility.Visible : Visibility.Collapsed;
        }

        _active = view;
        view.RefreshFocus();
    }

    private void OnTabKeyPressed(string action)
    {
        if (_active is null)
        {
            return;
        }

        switch (action)
        {
            case "new":
                AddTab(focusTarget: true);
                break;
            case "close":
                CloseTab(_active);
                break;
            case "next":
                CycleTab(1);
                break;
            case "prev":
                CycleTab(-1);
                break;
        }
    }

    private void CycleTab(int delta)
    {
        if (Tabs.Count < 2 || _active is null)
        {
            return;
        }

        int index = Tabs.IndexOf(_active);
        int next = (index + delta + Tabs.Count) % Tabs.Count;
        SelectTab(Tabs[next]);
    }

    private void CloseTab(SessionView view)
    {
        if (view.IsConnected && !Confirm("close this session?"))
        {
            return;
        }

        int index = Tabs.IndexOf(view);
        Tabs.Remove(view);
        TabInfos.Remove(TabInfos.First(info => ReferenceEquals(info.View, view)));
        TabHostsGrid.Children.Remove(view);
        view.DisposeSession();

        if (Tabs.Count == 0)
        {
            AddTab(focusTarget: true);
            return;
        }

        SelectTab(Tabs[Math.Min(index, Tabs.Count - 1)]);
    }

    private bool Confirm(string text)
    {
        MessageBoxResult result = MessageBox.Show(
            this,
            text,
            "ssh",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    // ---------------------------------------------------------------- tabs

    private void TabPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TabInfo info })
        {
            SelectTab(info.View);
        }
    }

    private void TabPill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle &&
            sender is FrameworkElement { DataContext: TabInfo info })
        {
            e.Handled = true;
            CloseTab(info.View);
        }
    }

    private void NewTab_Click(object sender, RoutedEventArgs e) => AddTab(focusTarget: true);

    private static SessionView? ViewFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        if (item.Parent is ContextMenu { PlacementTarget: FrameworkElement target } &&
            target.DataContext is TabInfo fromTarget)
        {
            return fromTarget.View;
        }

        return (item.DataContext as TabInfo)?.View;
    }

    private void CloseTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            CloseTab(view);
        }
    }

    private void DuplicateTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ViewFromMenu(sender) is { } view)
        {
            AddTab(view.Target, focusTarget: true);
        }
    }

    // ------------------------------------------------------------- keyboard

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (!ctrl)
        {
            return;
        }

        if (e.Key == Key.Tab)
        {
            CycleTab(shift ? -1 : 1);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.T)
        {
            AddTab(focusTarget: true);
            e.Handled = true;
        }
        else if (shift && e.Key == Key.W && _active is not null)
        {
            CloseTab(_active);
            e.Handled = true;
        }
    }

    // -------------------------------------------------------------- caption

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2 && !IsInsideButton(e.OriginalSource))
        {
            ToggleMaximize();
        }
    }

    private static bool IsInsideButton(object source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseCaption_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        Root.Margin = maximized ? new Thickness(8) : new Thickness(0);
        MaximizeGlyph.Data = Geometry.Parse(maximized ? RestoreGlyphData : MaximizeGlyphData);
        AutomationProperties.SetName(MaximizeGlyph, maximized ? "Restore" : "Maximize");
        if (MaximizeGlyph.Parent is Button maximizeButton)
        {
            AutomationProperties.SetName(maximizeButton, maximized ? "Restore" : "Maximize");
            maximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        int connected = Tabs.Count(tab => tab.IsConnected);
        if (connected > 0 && !Confirm($"{connected} sessions open · close all?"))
        {
            e.Cancel = true;
            return;
        }

        foreach (SessionView tab in Tabs.ToArray())
        {
            tab.DisposeSession();
        }
    }
}
