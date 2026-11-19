using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>One tab: connect row, message line, terminal card and status line.</summary>
public partial class SessionView : UserControl, INotifyPropertyChanged
{
    private string _tabTitle = "new";
    private string _badgeText = string.Empty;
    private Brush _badgeBrush = Brushes.Gray;
    private bool _hasBadge;
    private bool _isActive;
    private bool _connected;

    public SessionView()
    {
        InitializeComponent();
        TargetField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(TargetField_TextChanged));
        KeyPathField.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(KeyPathField_TextChanged));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TabTitle
    {
        get => _tabTitle;
        private set => Set(ref _tabTitle, value);
    }

    public string BadgeText
    {
        get => _badgeText;
        private set => Set(ref _badgeText, value);
    }

    public Brush BadgeBrush
    {
        get => _badgeBrush;
        private set => Set(ref _badgeBrush, value);
    }

    public bool HasBadge
    {
        get => _hasBadge;
        private set => Set(ref _hasBadge, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    public bool IsConnected => _connected;

    public string Target => TargetField.Text;

    public string TabAutomationName => $"{TabTitle} tab";

    public void SetTarget(string target)
    {
        TargetField.Text = target;
        TargetPlaceholder.Visibility = Visibility.Collapsed;
    }

    public void RefreshFocus()
    {
        if (IsActive && TerminalHost.Content is null)
        {
            TargetField.Focus();
        }
    }

    public void DisposeSession()
    {
        TerminalHost.Content = null;
        _connected = false;
    }

    public void FocusTarget()
    {
        TargetField.Focus();
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        // Wired in phase 3.
    }

    private void TargetField_TextChanged(object sender, TextChangedEventArgs e)
    {
        TargetPlaceholder.Visibility = string.IsNullOrEmpty(TargetField.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void KeyPathField_TextChanged(object sender, TextChangedEventArgs e)
    {
        KeyPlaceholder.Visibility = string.IsNullOrEmpty(KeyPathField.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AuthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyPathField is null || PasswordField is null)
        {
            return;
        }

        bool password = AuthCombo.SelectedIndex == 1;
        KeyPathField.Visibility = password ? Visibility.Collapsed : Visibility.Visible;
        KeyPlaceholder.Visibility = password ? Visibility.Collapsed : KeyPathField.IsKeyboardFocusWithin ? Visibility.Collapsed : Visibility.Visible;
        PasswordField.Visibility = password ? Visibility.Visible : Visibility.Collapsed;
    }
}
