using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// The one forwards editor. Its target is the live tab, or a saved session's working list in the connection dialog.
/// Save to session writes the set into the linked saved session.
/// </summary>
public partial class ForwardsCard : UserControl
{
    /// <summary>Says what an OpenSSH line is, on <c>or a line</c> and its field.</summary>
    private const string LineTooltip =
        "a forward in OpenSSH's notation, as ssh -L, -R and -D take it: L 8080:host:80 (a port here to the server side), R 9000:localhost:22 (a port on the server to this side), D 1080 (a SOCKS proxy here); [bind:] first listens elsewhere than 127.0.0.1";

    private readonly IForwardsTarget _target;
    private readonly ObservableCollection<ForwardRow> _rows = [];
    private bool _settingTarget;
    private bool _targetEdited;

    internal ForwardsCard(IForwardsTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _target = target;
        InitializeComponent();
        ForwardRows.ItemsSource = _rows;
        _target.Changed += OnTabChanged;
        Unloaded += (_, _) => _target.Changed -= OnTabChanged;
        ApplyMode();
        ApplyKind();
        UpdatePreview();
    }

    /// <summary>Raised by Close; the window then closes its overlay.</summary>
    public event Action? CloseRequested;

    /// <summary>Raised by Done in saved mode; the form takes the working list.</summary>
    public event Action? DoneRequested;

    /// <summary>The overlay closed: stop listening to the target.</summary>
    public void Detach() => _target.Changed -= OnTabChanged;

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

    /// <summary>Saved mode: Cancel and Done; live: Close, and no Done.</summary>
    private void ApplyMode()
    {
        bool live = _target.IsLive;
        ForwardClose.Content = live ? "_Close" : "Cancel";
        AutomationProperties.SetName(ForwardClose, live ? "Close forwards" : "Cancel forwards");
        ForwardDone.Visibility = live ? Visibility.Collapsed : Visibility.Visible;

        // In the dialog the page has no card of its own: no background, border or padding, and no heading, since the
        // dialog's title names the page. Its label column then starts where the form's does.
        ForwardsTitle.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        if (!live)
        {
            CardBorder.Background = Brushes.Transparent;
            CardBorder.BorderThickness = new Thickness(0);
            CardBorder.Padding = new Thickness(0);
        }

        ForwardLineField.ToolTip = LineTooltip;
        ForwardLineLabel.ToolTip = LineTooltip;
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
        string server = _target.Server;
        bool editable = _target.CanEdit;
        IReadOnlyList<ForwardState> states = _target.Forwards;
        bool live = _target.IsLive;

        // Update rows in place: rebuilding them drops the keyboard from a row's
        // button, and a browser hitting a refused forward changes the state
        // several times a second. Rows pair with states one-to-one from the
        // state's own position on, so two equal forwards get two rows; the
        // tail that no state claimed is removed.
        for (int i = 0; i < states.Count; i++)
        {
            ForwardState state = states[i];
            int index = -1;
            for (int j = i; j < _rows.Count; j++)
            {
                if (_rows[j].Forward == state.Forward)
                {
                    index = j;
                    break;
                }
            }

            if (index < 0)
            {
                _rows.Insert(i, new ForwardRow(state, server, editable, live, this));
                continue;
            }

            if (index != i)
            {
                _rows.Move(index, i);
            }

            _rows[i].Update(state, editable, this);
        }

        while (_rows.Count > states.Count)
        {
            _rows.RemoveAt(_rows.Count - 1);
        }

        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].SetRule(i > 0);
        }

        ForwardKindCombo.IsEnabled = editable;
        ForwardPortField.IsEnabled = editable;
        ForwardTargetField.IsEnabled = editable;
        ForwardLineField.IsEnabled = editable;
        ForwardAdd.IsEnabled = editable;
        ForwardSave.Visibility = _target.CanSave ? Visibility.Visible : Visibility.Collapsed;
        ForwardUnsaved.Visibility = _target.DiffersFromSaved ? Visibility.Visible : Visibility.Collapsed;
        if (!editable)
        {
            ClearTyped();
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

        ForwardPreview.Text = $"{forward.ToLine()}\n{forward.Describe(_target.Server)}";
        ForwardPreview.Visibility = Visibility.Visible;
    }

    private void Add_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(AddTypedAsync(), why => ShowError($"not added, {why}"));

    /// <summary>Returns false when the input is refused; the card then says why.</summary>
    private async Task<bool> AddTypedAsync()
    {
        if (!TryReadLine(out string line, out string lineError))
        {
            ShowError(lineError);
            return false;
        }

        if (!PortForward.TryParseAll(line, out IReadOnlyList<PortForward> parsed, out string parseError))
        {
            ShowError(parseError);
            return false;
        }

        if (parsed.Count != 1)
        {
            ShowError("one forward per Add");
            return false;
        }

        ShowError(string.Empty);
        bool byLine = ForwardLineField.Text.Trim().Length > 0;
        (string Line, string Port, string Target) added = (ForwardLineField.Text, ForwardPortField.Text, ForwardTargetField.Text);
        ForwardAdd.IsEnabled = false;
        try
        {
            string? reason = await _target.AddAsync(parsed[0]);
            if (reason is not null)
            {
                ShowError(reason);
                return false;
            }

            // Only what was added goes: the other way's fields, and what was typed while the server answered, stay.
            if (byLine)
            {
                if (ForwardLineField.Text == added.Line)
                {
                    ForwardLineField.Clear();
                    if (FieldsSayNoMoreThan(parsed[0]))
                    {
                        ClearFields();
                    }
                }
            }
            else if ((ForwardPortField.Text, ForwardTargetField.Text) == (added.Port, added.Target))
            {
                ClearFields();
            }

            Refresh();
            return true;
        }
        finally
        {
            ForwardAdd.IsEnabled = _target.CanEdit;
        }
    }

    private void ClearTyped()
    {
        ForwardLineField.Clear();
        ClearFields();
    }

    private void ClearFields()
    {
        ForwardPortField.Clear();
        ForwardTargetField.Clear();
        _targetEdited = false; // the next port fills it in again
    }

    /// <summary>The fields match the forward added as a line, or only its port with a target the app filled in.</summary>
    private bool FieldsSayNoMoreThan(PortForward added) =>
        TryReadLine(out string line, out _) &&
        PortForward.TryParse(line, out PortForward? typed) &&
        (typed == added || (!_targetEdited && PortForward.SameListenEndpoint(typed, added)));

    /// <summary>Something is typed that Add has not taken yet; a target the app filled in is nothing typed.</summary>
    private bool HasTyped =>
        ForwardLineField.Text.Trim().Length > 0 ||
        ForwardPortField.Text.Trim().Length > 0 ||
        (_targetEdited && ForwardKindCombo.SelectedIndex != 2 && ForwardTargetField.Text.Trim().Length > 0);

    private void Remove_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(Remove_ClickAsync(sender, e), why => ShowError($"not removed, {why}"));

    private async Task Remove_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ForwardRow row })
        {
            return;
        }

        row.SetRemoving(true);
        bool removed = false;
        try
        {
            removed = await _target.RemoveAsync(row.Forward);
        }
        finally
        {
            if (!removed)
            {
                row.SetRemoving(false);
                ShowError("not removed");
            }
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(Open_ClickAsync(sender, e), why => ShowError($"cannot open the link, {why}"));

    private async Task Open_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ForwardRow row } &&
            row.Forward.Kind == ForwardKind.Local &&
            !await LinkOpener.OpenAsync(row.Forward.OpenUrl))
        {
            ShowError("cannot open the link");
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(Save_ClickAsync(sender, e), why => ShowError($"not saved, {why}"));

    private async Task Save_ClickAsync(object sender, RoutedEventArgs e)
    {
        ForwardSave.IsEnabled = false;
        try
        {
            string? error = await _target.SaveAsync();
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

    private void Done_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(Done_ClickAsync(sender, e), why => ShowError($"not added, {why}"));

    private async Task Done_ClickAsync(object sender, RoutedEventArgs e)
    {
        // What stands in the fields looks like one of the list: it goes along, or says why it can not (PLAN.md 3.5).
        while (HasTyped)
        {
            if (!await AddTypedAsync())
            {
                return;
            }
        }

        DoneRequested?.Invoke();
    }

    private void ShowError(string text)
    {
        ForwardError.Text = text;
        Live.Announce(ForwardError);
    }

    /// <summary>A row is updated in place so that its buttons keep the keyboard.</summary>
    private sealed class ForwardRow : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly bool _live;
        private string _stateText;
        private Brush _stateBrush;
        private bool _editable;
        private bool _removing;
        private Visibility _ruleVisibility = Visibility.Collapsed;

        public ForwardRow(ForwardState state, string server, bool editable, bool live, ForwardsCard card)
        {
            Forward = state.Forward;
            Line = state.Forward.ToLine();
            Sentence = state.Forward.Describe(server);
            _live = live;
            OpenVisibility = live && state.Forward.Kind == ForwardKind.Local ? Visibility.Visible : Visibility.Collapsed;
            _stateText = string.Empty;
            _stateBrush = (Brush)card.FindResource("Dim");
            Update(state, editable, card);
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public PortForward Forward { get; }

        public string Line { get; }

        public string Sentence { get; }

        public Visibility OpenVisibility { get; }

        /// <summary>A 1 px line above every row but the first.</summary>
        public Visibility RuleVisibility
        {
            get => _ruleVisibility;
            private set => Set(ref _ruleVisibility, value, nameof(RuleVisibility));
        }

        /// <summary>The live tab's state follows " · "; a saved list has none.</summary>
        public string StateSeparator => _live ? " · " : string.Empty;

        public string StateText
        {
            get => _stateText;
            private set => Set(ref _stateText, value, nameof(StateText));
        }

        public Brush StateBrush
        {
            get => _stateBrush;
            private set => Set(ref _stateBrush, value, nameof(StateBrush));
        }

        /// <summary>False while this row's Remove runs, and while the tab is not connected.</summary>
        public bool RemoveEnabled => _editable && !_removing;

        public void Update(ForwardState state, bool editable, ForwardsCard card)
        {
            StateText = !_live ? string.Empty : state.Status switch
            {
                ForwardStatus.Listening => state.Reason.Length > 0 ? $"listening {state.Reason}" : "listening",
                ForwardStatus.Failed => $"failed: {state.Reason}{(state.TryingAgain ? " · trying again" : string.Empty)}",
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
            SetEditable(editable);
        }

        public void SetRule(bool ruleAbove) => RuleVisibility = ruleAbove ? Visibility.Visible : Visibility.Collapsed;

        public void SetRemoving(bool removing)
        {
            if (_removing == removing)
            {
                return;
            }

            _removing = removing;
            Notify(nameof(RemoveEnabled));
        }

        private void SetEditable(bool editable)
        {
            if (_editable == editable)
            {
                return;
            }

            _editable = editable;
            Notify(nameof(RemoveEnabled));
        }

        private void Set<T>(ref T field, T value, string name)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return;
            }

            field = value;
            Notify(name);
        }

        private void Notify(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}
