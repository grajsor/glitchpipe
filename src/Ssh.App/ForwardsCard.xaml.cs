using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The connected tab's forwards (spec 3): each row reads back in plain words
/// with its state; add, remove and open in the browser act on the live
/// session; Save to session writes the set into the linked saved session.
/// </summary>
public partial class ForwardsCard : UserControl
{
    private readonly SessionView _view;
    private readonly ObservableCollection<ForwardRow> _rows = [];
    private bool _settingTarget;
    private bool _targetEdited;

    public ForwardsCard(SessionView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        _view = view;
        InitializeComponent();
        ForwardRows.ItemsSource = _rows;
        _view.TabForwardsChanged += OnTabChanged;
        Unloaded += (_, _) => _view.TabForwardsChanged -= OnTabChanged;
        ApplyKind();
        UpdatePreview();
    }

    /// <summary>Raised by the card's Close button; the window closes its overlay.</summary>
    public event Action? CloseRequested;

    /// <summary>The overlay closed: stop listening to the tab.</summary>
    public void Detach() => _view.TabForwardsChanged -= OnTabChanged;

    /// <summary>Fills the card the first time it is shown and puts the keyboard on the port.</summary>
    public void Open()
    {
        Refresh();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ForwardPortField.IsEnabled)
            {
                ForwardPortField.Focus();
            }
            else
            {
                ForwardClose.Focus();
            }
        });
    }

    private void OnTabChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(Refresh);
            return;
        }

        Refresh();
    }

    private void Refresh()
    {
        _rows.Clear();
        string server = _view.ForwardsServer;
        bool editable = _view.CanEditForwards;
        foreach (ForwardState forward in _view.CardForwards)
        {
            _rows.Add(new ForwardRow(forward, server, editable, this));
        }

        ForwardKindCombo.IsEnabled = editable;
        ForwardPortField.IsEnabled = editable;
        ForwardTargetField.IsEnabled = editable;
        ForwardLineField.IsEnabled = editable;
        ForwardAdd.IsEnabled = editable;
        ForwardSave.Visibility = _view.CanSaveForwards ? Visibility.Visible : Visibility.Collapsed;
        ForwardUnsaved.Visibility = _view.ForwardsDifferFromSaved ? Visibility.Visible : Visibility.Collapsed;
        if (!editable)
        {
            ForwardPortField.Clear();
            ForwardTargetField.Clear();
            ForwardLineField.Clear();
            ForwardPreview.Visibility = Visibility.Collapsed;
        }
    }

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ForwardTargetField is null)
        {
            return;
        }

        ApplyKind();
        UpdatePreview();
    }

    private void ApplyKind()
    {
        bool dynamic = ForwardKindCombo.SelectedIndex == 2;
        ForwardTargetField.Visibility = dynamic ? Visibility.Collapsed : Visibility.Visible;
        ForwardTargetField.Margin = dynamic ? new Thickness(0) : new Thickness(8, 0, 0, 0);
        if (!dynamic && !_targetEdited)
        {
            PrefillTarget();
        }
    }

    private void Port_Changed(object sender, TextChangedEventArgs e)
    {
        if (_settingTarget)
        {
            return;
        }

        if (!_targetEdited)
        {
            PrefillTarget();
        }

        UpdatePreview();
    }

    private void PrefillTarget()
    {
        if (ForwardKindCombo.SelectedIndex == 2)
        {
            return;
        }

        string port = ForwardPortField.Text.Trim();
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 65535)
        {
            return;
        }

        _settingTarget = true;
        try
        {
            ForwardTargetField.Text = $"127.0.0.1:{number}";
            _targetEdited = false;
        }
        finally
        {
            _settingTarget = false;
        }
    }

    private void Target_Changed(object sender, TextChangedEventArgs e)
    {
        if (_settingTarget)
        {
            return;
        }

        _targetEdited = true;
        UpdatePreview();
    }

    private void Line_Changed(object sender, TextChangedEventArgs e) => UpdatePreview();

    /// <summary>The line the Add button would make: the advanced line when not empty, else the fields.</summary>
    private bool TryReadLine(out string line, out string error)
    {
        line = ForwardLineField.Text.Trim();
        error = string.Empty;
        if (line.Length > 0)
        {
            return true;
        }

        string portText = ForwardPortField.Text.Trim();
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            error = "port must be 1–65535";
            return false;
        }

        switch (ForwardKindCombo.SelectedIndex)
        {
            case 2:
                line = $"D {port}";
                return true;

            default:
                string target = ForwardTargetField.Text.Trim();
                if (target.Length == 0)
                {
                    target = $"127.0.0.1:{port}";
                }

                if (!target.Contains(':', StringComparison.Ordinal) && !target.Contains("]:", StringComparison.Ordinal))
                {
                    error = "target must be host:port";
                    return false;
                }

                line = $"{(ForwardKindCombo.SelectedIndex == 1 ? "R" : "L")} {port}:{target}";
                return true;
        }
    }

    private void UpdatePreview()
    {
        if (ForwardPreview is null || ForwardKindCombo is null)
        {
            return;
        }

        if (!TryReadLine(out string line, out _) ||
            !PortForward.TryParse(line, out PortForward? forward))
        {
            ForwardPreview.Text = string.Empty;
            ForwardPreview.Visibility = Visibility.Collapsed;
            return;
        }

        ForwardPreview.Text = $"{forward.ToLine()}\n{forward.Describe(_view.ForwardsServer)}";
        ForwardPreview.Visibility = Visibility.Visible;
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadLine(out string line, out string lineError))
        {
            ShowError(lineError);
            return;
        }

        if (!PortForward.TryParseAll(line, out IReadOnlyList<PortForward> parsed, out string parseError))
        {
            ShowError(parseError);
            return;
        }

        if (parsed.Count != 1)
        {
            ShowError("one forward per Add");
            return;
        }

        ShowError(string.Empty);
        ForwardAdd.IsEnabled = false;
        try
        {
            string? reason = await _view.AddForwardAsync(parsed[0]);
            if (reason is not null)
            {
                ShowError(reason);
                return;
            }

            ForwardLineField.Clear();
            Refresh();
        }
        finally
        {
            ForwardAdd.IsEnabled = _view.CanEditForwards;
        }
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ForwardRow row })
        {
            return;
        }

        if (!await _view.RemoveForwardAsync(row.Forward))
        {
            ShowError("not removed");
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ForwardRow row } &&
            row.Forward.Kind == ForwardKind.Local)
        {
            _ = LinkOpener.Open($"http://localhost:{row.Forward.BindPort}/");
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        ForwardSave.IsEnabled = false;
        try
        {
            string? error = await _view.SaveForwardsToSessionAsync();
            if (error is not null)
            {
                ShowError(error);
            }
        }
        finally
        {
            ForwardSave.IsEnabled = true;
            Refresh();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void ShowError(string text) => ForwardError.Text = text;

    /// <summary>One forward in the card's list; rebuilt whenever the set or a state changes.</summary>
    private sealed class ForwardRow
    {
        public ForwardRow(ForwardState state, string server, bool editable, ForwardsCard card)
        {
            Forward = state.Forward;
            Line = state.Forward.ToLine();
            Sentence = state.Forward.Describe(server);
            StateText = state.Status switch
            {
                ForwardStatus.Listening => "listening",
                ForwardStatus.Failed => $"failed: {state.Reason}",
                ForwardStatus.Refused => $"target refused {state.RefusedAt?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}" +
                    (state.Reason.Length > 0 ? $" · {state.Reason}" : string.Empty),
                _ => "not connected",
            };
            StateBrush = state.Status switch
            {
                ForwardStatus.Failed => (Brush)card.FindResource("Bad"),
                ForwardStatus.Refused => (Brush)card.FindResource("Warn"),
                _ => (Brush)card.FindResource("Dim"),
            };
            OpenVisibility = state.Forward.Kind == ForwardKind.Local ? Visibility.Visible : Visibility.Collapsed;
            RemoveEnabled = editable;
        }

        public PortForward Forward { get; }

        public string Line { get; }

        public string Sentence { get; }

        public string StateText { get; }

        public Brush StateBrush { get; }

        public Visibility OpenVisibility { get; }

        public bool RemoveEnabled { get; }
    }
}
