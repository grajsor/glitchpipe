using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// The tab's port forwards: the Forwards card's view of them, saving them, and the form's list.
public partial class SessionView
{
    private bool _forwardsUpdatePending;

    /// <summary>The card's changes on their way to sessions.json.</summary>
    private int _forwardsSaving;

    /// <summary>
    /// The writes of every tab's card, one after another in the order they were
    /// made: a forward added and removed at once must not end up saved.
    /// </summary>
    private static Task s_forwardWrites = Task.CompletedTask;

    /// <summary>
    /// A tab and its Duplicates on one connection: one of them has the forwards
    /// (PLAN.md 3.5). Empty once that tab is closed, until another takes them.
    /// </summary>
    private sealed class ForwardsGroup
    {
        public SessionView? Owner { get; set; }

        /// <summary>The open Duplicates, oldest first.</summary>
        public List<SessionView> Copies { get; } = [];

        /// <summary>What the last owner had when it closed.</summary>
        public LeftForwards Left { get; set; } = new([], string.Empty, false, Task.CompletedTask);
    }

    /// <summary>A closed tab's forwards, what they were compared with, and when their ports are free.</summary>
    private sealed record LeftForwards(IReadOnlyList<PortForward> Forwards, string Baseline, bool BaselineSet, Task Stopped);

    internal bool CanEditForwards => IsConnected && TerminalShowing;

    /// <summary>The tab menu's Forwards… is only for a connected SSH tab.</summary>
    internal bool HasForwardsMenu => IsConnected && TerminalShowing && _sharedWith.Length == 0 && !IsLocal;

    /// <summary>True for a tab that adopted a shell on another tab's connection.</summary>
    internal bool IsSharedShell => _sharedWith.Length > 0;

    internal string SharedForwardsOwner => $"forwards belong to {_sharedWith}";

    /// <summary>The card's rows: the live set, or the tab's set with no session.</summary>
    internal IReadOnlyList<ForwardState> CardForwards =>
        IsConnected && _session is { } session
            ? session.Forwards
            : [.. (_tabForwards ?? []).Select(forward => new ForwardState(forward, ForwardStatus.NotConnected, string.Empty, null))];

    /// <summary>The server's name in the card's sentences: the connected host, else the tab's.</summary>
    internal string ForwardsServer => _session?.Host is { Length: > 0 } host ? host : ServerName(_own.Form.Host);

    /// <summary>
    /// True when something of the tab's set is not saved in its session (or, with no
    /// session, not in the form's first set). Not while a change is being saved.
    /// </summary>
    internal bool ForwardsDifferFromSaved =>
        _forwardsBaselineSet && _forwardsSaving == 0 && CurrentForwardsText != _forwardsBaseline;

    /// <summary>Save to Session is offered only for a tab opened from a saved session with unsaved changes.</summary>
    internal bool CanSaveForwards => _linkedSession is { Name.Length: > 0 } && ForwardsDifferFromSaved;

    /// <summary>Raised after the tab's forward set or a forward's state changes.</summary>
    internal event Action? TabForwardsChanged;

    /// <summary>The live tab as the Forwards card's target.</summary>
    internal IForwardsTarget LiveForwards { get; }

    /// <summary>The one editor's live half: states, Open and Save to Session belong to the tab.</summary>
    private sealed class LiveForwardsTarget(SessionView view) : IForwardsTarget
    {
        public IReadOnlyList<ForwardState> Forwards => view.CardForwards;

        public string Server => view.ForwardsServer;

        public bool CanEdit => view.CanEditForwards;

        public bool IsLive => true;

        public bool CanSave => view.CanSaveForwards;

        public bool DiffersFromSaved => view.ForwardsDifferFromSaved;

        public event Action? Changed
        {
            add => view.TabForwardsChanged += value;
            remove => view.TabForwardsChanged -= value;
        }

        public Task<string?> AddAsync(PortForward forward) => view.AddForwardAsync(forward);

        public Task<bool> RemoveAsync(PortForward forward) => view.RemoveForwardAsync(forward);

        public Task<string?> SaveAsync() => view.SaveForwardsToSessionAsync();
    }

    /// <summary>The tab's set, or the form's saved one that replaces it when the connection ends.</summary>
    private string CurrentForwardsText =>
        string.Join('\n', (_savedForwards ?? _tabForwards ?? []).Select(forward => forward.ToLine()));

    /// <summary>
    /// Adds a forward to the live session, then to the tab's set and its saved
    /// session; null means it listens, saved or not.
    /// </summary>
    internal async Task<string?> AddForwardAsync(PortForward forward)
    {
        if (_session is not { } session)
        {
            return "not connected";
        }

        string? reason = await Task.Run(() => session.AddForward(forward));
        if (reason is null)
        {
            _tabForwards ??= [];
            if (_groupForwards.Contains(forward))
            {
                // Left to the first tab until now; this tab has it from here on.
                _groupForwards = [.. _groupForwards.Where(left => left != forward)];
                _ = _tabForwards.Remove(forward);
            }

            _tabForwards.Add(forward);
            if (_savedForwards is { Count: < PortForward.MaxForwards } saved && !saved.Contains(forward))
            {
                saved.Add(forward);
            }

            _ = SaveForwardChangeAsync(forward, added: true);
            RaiseForwardsChanged();
        }

        return reason;
    }

    /// <summary>Removes a forward from the live session, the tab's set and its saved session.</summary>
    internal async Task<bool> RemoveForwardAsync(PortForward forward)
    {
        Session? session = _session;
        bool removed = await Task.Run(() => session?.RemoveForward(forward) ?? false);
        if (removed)
        {
            _tabForwards?.Remove(forward);
            _savedForwards?.Remove(forward);
            _ = SaveForwardChangeAsync(forward, added: false);
            RaiseForwardsChanged();
        }

        return removed;
    }

    /// <summary>
    /// Add and Remove in the card are saved at once (PLAN.md 3.5), only that one forward, as other tabs may have saved
    /// others. If saving fails, the card's note and Save to Session remain.
    /// </summary>
    private async Task SaveForwardChangeAsync(PortForward forward, bool added)
    {
        if (_linkedSession is not { Name.Length: > 0 } linked)
        {
            return;
        }

        string? error;
        _forwardsSaving++;
        try
        {
            error = await WriteForwardsAsync(linked.Name, text => WithForward(text, forward, added));
        }
        finally
        {
            _forwardsSaving--;
        }

        if (IsClosed)
        {
            return;
        }

        if (error is null)
        {
            // Not the file's whole list: another tab's saves are not this tab's difference.
            _forwardsBaseline = WithForward(_forwardsBaseline, forward, added);
        }

        TabForwardsChanged?.Invoke();
    }

    /// <summary>Adds the forward's line if it is missing, or takes it out. The other lines stay as they are.</summary>
    private static string WithForward(string text, PortForward forward, bool added)
    {
        List<string> lines = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        int at = lines.FindIndex(line => PortForward.TryParse(line, out PortForward? there) && there == forward);
        if (added && at < 0)
        {
            lines.Add(forward.ToLine());
        }
        else if (!added && at >= 0)
        {
            lines.RemoveAt(at);
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Changes the forwards of the saved session <paramref name="name"/> as they are on disk by then, off the window's
    /// thread; all else stays as on disk. The reason when it could not, else null.
    /// </summary>
    private static async Task<string?> WriteForwardsAsync(string name, Func<string, string> change)
    {
        Task<string?> write = s_forwardWrites.ContinueWith(
            _ => WriteForwards(name, change), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        s_forwardWrites = write;
        return await write;
    }

    /// <summary>At app exit, waits a moment for card changes that are not in the file yet.</summary>
    internal static void FinishForwardWrites() => Task.WaitAny([s_forwardWrites], TimeSpan.FromSeconds(2));

    private static string? WriteForwards(string name, Func<string, string> change)
    {
        try
        {
            var store = new SavedSessionStore();

            // Locked from read to write, or another window's save in between makes this one refuse.
            using IDisposable held = AppFile.Sessions.Lock();
            SavedSessionLoadResult loaded = store.Load();
            if (loaded.Error is { Length: > 0 } problem)
            {
                return problem;
            }

            var sessions = loaded.Sessions.ToList();
            int index = sessions.FindIndex(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return $"saved session {name} is gone";
            }

            string before = sessions[index].Forwards;
            string after = change(before);
            if (after != before)
            {
                sessions[index] = sessions[index] with { Forwards = after };
                store.Save(sessions);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"could not save: {ex.Message}";
        }
    }

    /// <summary>Writes the tab's set into its saved session, replacing only that session's forwards; all else stays as on disk.</summary>
    internal async Task<string?> SaveForwardsToSessionAsync()
    {
        if (_linkedSession is not { Name.Length: > 0 } linked)
        {
            return "not linked to a saved session";
        }

        string text = CurrentForwardsText;
        if (await WriteForwardsAsync(linked.Name, _ => text) is { } error)
        {
            return error;
        }

        // Saving forwards does not change the colour: the pill keeps what it shows.
        SetLinkedSession(linked with { Forwards = text }, _colourName);
        RecordChanged?.Invoke();
        _forwardsBaseline = text;
        _forwardsBaselineSet = true;
        _own = _own with { Filled = _own.Filled with { Forwards = text } };
        if (IsFormShown)
        {
            _formFilled = _formFilled with { Forwards = text };
        }

        _ = _savedStore.LoadIfChanged();
        RaiseForwardsChanged();
        return null;
    }

    private void RaiseForwardsChanged()
    {
        SyncFormForwards();
        TabForwardsChanged?.Invoke();
        UpdateConnectedStatus();
    }

    /// <summary>
    /// The tab's current set goes into the record, so a later Connect starts what it displays, and into the open form's
    /// list. A tab with no set of its own (a Duplicate on the first tab's connection) keeps the form's. The app put the
    /// set there: Save does not take it for an edit. With <paramref name="keepEdited"/>, forwards typed in the open form
    /// stay in the form; the record gets the tab's set, so Cancel shows that again.
    /// </summary>
    private void SyncFormForwards(bool keepEdited = false)
    {
        if ((_savedForwards ?? _tabForwards) is null)
        {
            return;
        }

        string text = CurrentForwardsText;
        if (_own.Form.Protocol == SessionProtocol.Ssh && _own.Form.Forwards != text)
        {
            _own = _own with { Form = _own.Form with { Forwards = text }, Filled = _own.Filled with { Forwards = text } };
        }

        if (!IsFormShown)
        {
            return;
        }

        if (keepEdited && FormForwardsText != _formFilled.Forwards)
        {
            return;
        }

        if (text == FormForwardsText)
        {
            return;
        }

        SetFormForwards(text);
        _formFilled = _formFilled with { Forwards = FormForwardsText };
    }

    /// <summary>True when another open tab of the group has the forwards; a closed one's are taken by the first that asks.</summary>
    private bool GroupForwardsAreElsewhere()
    {
        if (_forwardsGroup is not { } group)
        {
            return false;
        }

        group.Owner ??= this;
        return !ReferenceEquals(group.Owner, this);
    }

    /// <summary>Connecting with the form's forwards makes them this Duplicate's own.</summary>
    private void LeaveForwardsGroup()
    {
        if (_forwardsGroup is { } group && !ReferenceEquals(group.Owner, this))
        {
            _ = group.Copies.Remove(this);
            _forwardsGroup = null;
            _groupForwards = [];
        }
    }

    /// <summary>
    /// A closed tab's forwards go to its oldest copy on a shared connection (PLAN.md 3.5), once their ports are free.
    /// </summary>
    private static async Task HandForwardsOnAsync(ForwardsGroup group)
    {
        // A closing window closes its other tabs first: none of them is to take anything.
        await Dispatcher.Yield(DispatcherPriority.Normal);
        LeftForwards left = group.Left;
        await left.Stopped;
        if (group.Owner is not null || group.Copies.Find(copy => copy.IsSharedShell && copy.CanShareShell) is not { } heir)
        {
            return;
        }

        group.Owner = heir;
        heir._tabForwards = [.. left.Forwards];
        heir._groupForwards = [];
        (heir._forwardsBaseline, heir._forwardsBaselineSet) = (left.Baseline, left.BaselineSet);
        await heir._session!.TakeForwardsAsync(left.Forwards);
        if (heir.IsClosed)
        {
            return; // they went on to the next copy
        }

        // Only now does its Forwards… open: a forward added while the others started would be lost.
        heir._sharedWith = string.Empty;
        heir.SyncFormForwards(keepEdited: true); // forwards that are being edited are kept

        heir.RecordChanged?.Invoke();
        heir.TabForwardsChanged?.Invoke();
        foreach (SessionView copy in group.Copies)
        {
            if (copy.IsSharedShell)
            {
                copy._sharedWith = heir.TabTitle;
            }

            if (copy.IsConnected)
            {
                copy.UpdateConnectedStatus(keepPassingWord: true);
            }
        }
    }

    /// <summary>When a connection ends or starts, forwards saved in the form meanwhile become the tab's set.</summary>
    private void TakeSavedForwards()
    {
        if (_savedForwards is { } saved && _tabForwards is not null)
        {
            _tabForwards = saved;
        }

        _savedForwards = null;
    }

    /// <summary>The tab's own forwards, parsed from its record. A value the parse refuses is a bug, never one to drop quietly.</summary>
    private List<PortForward> OwnForwards()
    {
        if (!PortForward.TryParseAll(_own.Form.Forwards, out IReadOnlyList<PortForward> forwards, out string error))
        {
            throw new InvalidOperationException($"forwards were validated on load: {error}");
        }

        return [.. forwards];
    }

    /// <summary>
    /// The form's list from a saved value. Both callers pass what was already validated, so a value the parse refuses
    /// is a bug, never one to drop quietly.
    /// </summary>
    private void SetFormForwards(string text)
    {
        if (!PortForward.TryParseAll(text, out IReadOnlyList<PortForward> forwards, out string error))
        {
            throw new InvalidOperationException($"forwards were validated on load: {error}");
        }

        _formForwards.Clear();
        _formForwards.AddRange(forwards);
        RenderFormForwards();
    }

    private void RenderFormForwards()
    {
        if (FormForwardsList is null)
        {
            return;
        }

        string server = ForwardsServerName();
        FormForwardsList.Items.Clear();
        for (int i = 0; i < _formForwards.Count; i++)
        {
            _ = FormForwardsList.Items.Add(FormForwardRowElement(_formForwards[i], server, ruleAbove: i > 0));
        }

        FormForwardsNone.Visibility = _formForwards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string[] exposed = [.. _formForwards
            .Where(forward => !PortForward.IsLoopback(forward.BindHost))
            .Select(forward => forward.Display)];
        ForwardsExposure.Text = exposed.Length == 0 ? string.Empty : $"exposed beyond this machine: {string.Join(", ", exposed)}";
        ForwardsExposure.Visibility = exposed.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Shows the sentence in 13 px Fg above the OpenSSH line in 11 px Dim.</summary>
    private FormForwardRow FormForwardRowElement(PortForward forward, string server, bool ruleAbove)
    {
        var row = new FormForwardRow
        {
            Margin = new Thickness(0, 0, 0, 6),
        };
        AutomationProperties.SetAutomationId(row, "FormForwardRow");
        if (ruleAbove)
        {
            row.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)FindResource("Line"),
                Margin = new Thickness(0, 0, 0, 6),
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = forward.Describe(server),
            FontSize = 13,
            Foreground = (Brush)FindResource("Fg"),
            TextWrapping = TextWrapping.Wrap,
        });
        string line = forward.ToLine();
        row.Children.Add(new TextBlock
        {
            Text = line,
            FontSize = 11,
            Foreground = (Brush)FindResource("Dim"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });
        AutomationProperties.SetName(row, line);
        return row;
    }

    /// <summary>StackPanel has no automation peer; a layout test reads each row's id and name.</summary>
    private sealed class FormForwardRow : StackPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    /// <summary>The lines the form would save.</summary>
    private string FormForwardsText => string.Join('\n', _formForwards.Select(forward => forward.ToLine()));

    /// <summary>Edit Forwards…: the one editor as a page of the connection dialog, on a working copy of the form's list.</summary>
    private void EditForwardsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dialog is not { } dialog || _editorCard is not null)
        {
            return;
        }

        var target = new SavedForwardsTarget(_formForwards, ForwardsServerName());
        var card = new ForwardsCard(target);
        _editorTarget = target;
        _editorCard = card;
        _editorBack = () => EndForwardsEditor(dialog, card, done: false);
        _editorDone = () => EndForwardsEditor(dialog, card, done: true);
        dialog.PageBackRequested += _editorBack;
        card.CloseRequested += _editorBack;
        card.DoneRequested += _editorDone;
        dialog.ShowPage(card, $"forwards · {FormTitle.Text}");
        card.Open();
    }

    /// <summary>Done takes the working list; Cancel and Escape leave the form's list unchanged.</summary>
    private void EndForwardsEditor(ModalDialog dialog, ForwardsCard card, bool done)
    {
        if (!ReferenceEquals(_editorCard, card))
        {
            return;
        }

        if (done && _editorTarget is { } target)
        {
            _formForwards.Clear();
            _formForwards.AddRange(target.Lines);
            RenderFormForwards();
        }

        dialog.PageBackRequested -= _editorBack;
        card.CloseRequested -= _editorBack;
        card.DoneRequested -= _editorDone;
        _editorCard = null;
        _editorTarget = null;
        dialog.ShowForm();
        EditForwardsButton.Focus();
    }

    private static string CanonicalForwards(string text) =>
        PortForward.TryParseAll(text, out IReadOnlyList<PortForward> forwards, out _)
            ? string.Join('\n', forwards.Select(forward => forward.ToLine()))
            : text.Trim();

    /// <summary>One rebuild per burst of refusals: a browser opens many connections at once.</summary>
    private void OnForwardsChanged()
    {
        if (IsClosed || _forwardsUpdatePending)
        {
            return;
        }

        _forwardsUpdatePending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            _forwardsUpdatePending = false;
            UpdateConnectedStatus();
            TabForwardsChanged?.Invoke();
        });
    }

    /// <summary>The host in the target field, as the sentences name the server.</summary>
    private string ForwardsServerName() => ServerName(TargetField.Text);

    private static string ServerName(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return "the server";
        }

        try
        {
            (_, string host, _) = Session.ParseTarget(text.Contains('@', StringComparison.Ordinal) ? text : "user@" + text);
            return host;
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            return text;
        }
    }
}
