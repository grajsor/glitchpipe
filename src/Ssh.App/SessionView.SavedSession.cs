using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

// The tab and its saved session: filling the form from one, saving the form as one, a rename, and the recent list.
public partial class SessionView
{
    /// <summary>
    /// The tab is connected to another host or port than its session's (Connect with
    /// unsaved edits): it is titled as a typed target (PLAN.md 3.1).
    /// </summary>
    private bool IsOneOff =>
        _linkedSession is { Name.Length: > 0 } linked && _titleHost.Length > 0 && !IsAt(linked, _titleHost, _titlePort);

    private static bool IsAt(SavedSession session, string host, int port) =>
        session.Port == port && string.Equals(session.Host.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>One place that links a tab to a saved session, and tells its pill the colour it has on screen.</summary>
    private void SetLinkedSession(SavedSession? session, string? colourOnScreen = null)
    {
        _linkedSession = session;
        _colourName = session is null ? string.Empty : colourOnScreen ?? _savedStore.ColourOf(session);
        RefreshTitle();
    }

    /// <summary>
    /// What Duplicate tab copies: the form, keeping the saved session's name
    /// (so its saved password applies) while the target is unchanged. Null
    /// when the form has no valid connection.
    /// </summary>
    public (SavedSession? Settings, LoginReuse? Reuse) DuplicateSettings()
    {
        if (!TryReadForm("tab", out SavedSession session, out _))
        {
            // As in ShowForm: a user with an @ cannot be saved, but it connects.
            if (FormIsRdp || !TryFormTarget(out _, out _))
            {
                return (null, null);
            }

            session = FormAsItStands("tab");
        }

        if (session.Protocol == SessionProtocol.Rdp)
        {
            // A copy asks for the rdp password again; the saved one is per session.
            return (session with { Name = string.Empty }, null);
        }

        if (_tabForwards is { } tabForwards)
        {
            // The copy starts with the tab's live set, not the saved session's.
            session = session with { Forwards = string.Join('\n', tabForwards.Select(forward => forward.ToLine())) };
        }

        bool same = _linkedSession is { } linked &&
            string.Equals(linked.Target, session.Target, StringComparison.OrdinalIgnoreCase);
        session = session with { Name = same ? _linkedSession!.Name : string.Empty };

        // What was edited in this form and not saved is an edit in the copy's too.
        SavedSession filled = session.Forwards == FormForwardsText ? _formFilled : _formFilled with { Forwards = session.Forwards };
        _forwardsGroup ??= new ForwardsGroup { Owner = this };
        s_copied.Add(session, new CopiedTab(filled, _formLogin, _forwardsGroup));
        return (session, _loginReuse);
    }

    private const string SessionsUnread = "saved sessions could not be read · ";

    /// <summary>
    /// Reads the sessions for the form's folder list, the jump hosts and the
    /// name checks; a file that cannot be read leaves Save off (PLAN.md 4.1),
    /// and the drawer shows its sentence.
    /// </summary>
    private void LoadSavedSessions()
    {
        SavedSessionLoadResult result = _savedStore.LoadIfChanged();
        if (!ReferenceEquals(result, _shownSaved))
        {
            // The cache hands back the same result while the file is unchanged:
            // then the list already shows it (2,000 sessions cost about 40 ms to refill).
            _shownSaved = result;
            _savedSessions.Clear();
            foreach (SavedSession session in result.Sessions
                         .OrderBy(session => session.Folder.Length == 0 ? 0 : 1)
                         .ThenBy(session => session.Folder, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(session => session.Name, StringComparer.OrdinalIgnoreCase))
            {
                _savedSessions.Add(session);
            }
        }

        if (_savedReadOnly && result.Error is null && MessageText.Text.StartsWith(SessionsUnread, StringComparison.Ordinal))
        {
            ShowMessage(string.Empty, "Dim");
        }

        _savedReadOnly = result.Error is not null;
        _savedError = result.Error ?? string.Empty;

        string folder = FormFolder.Text;
        FormFolder.ItemsSource = result.Folders;
        FormFolder.Text = folder;

        RefreshFormButtons();
        ShowJumpChoices(FormName.Text.Trim(), FormJump());
    }

    /// <summary>Fills the form from a saved session and links the tab to it.</summary>
    private void ApplySavedSession(SavedSession session)
    {
        _openingSaved = true;
        OpeningSession = string.Empty;
        _passphraseMode = false;
        _askedField = null;
        PasswordField.Clear();
        if (!IsConnected)
        {
            _titleUser = SavedSession.EffectiveUserOf(session.User, session.AskUser);
            _titleHost = session.Host;
            _titlePort = session.Port;
        }

        _titleName = session.Name;
        SetLinkedSession(session);
        if (_titleHost.Length == 0)
        {
            TabTitle = "new";
        }

        ProtocolCombo.SelectedIndex = (int)session.Protocol;
        _sshMethod = null;
        RdpClipboardCheck.IsChecked = session.Rdp.Clipboard;
        RdpDrivesCheck.IsChecked = session.Rdp.Drives;
        RdpPrintersCheck.IsChecked = session.Rdp.Printers;
        RdpSmartCardsCheck.IsChecked = session.Rdp.SmartCards;
        RdpAudioCombo.SelectedIndex = (int)session.Rdp.Audio;
        RdpKeysCombo.SelectedIndex = (int)session.Rdp.Keys;
        RdpLeaveKeysCheck.IsChecked = session.Rdp.LeaveKeys;
        GatewayField.Text = session.Rdp.Gateway;
        GatewayUserField.Text = session.Rdp.GatewayUser;
        GatewayPasswordField.Clear();
        FormTitle.Text = session.Name.Length > 0 ? session.CardName : "new connection";
        _dialog?.SetTitle(FormTitle.Text);
        FormName.Text = session.Name;
        FormFolder.Text = session.Folder;
        FormColour.SelectedIndex = session.Colour.Length == 0 ? 0 : SessionColours.Names.ToList().IndexOf(session.Colour) + 1;
        TargetField.Text = session.Host;
        PortField.Text = session.Port.ToString(CultureInfo.InvariantCulture);
        UserField.Text = session.User;
        UserModeCombo.SelectedIndex = session.AskUser ? 1 : 0;
        AuthCombo.SelectedIndex = (int)session.Auth;
        RefreshKeys();
        ChooseKey(KeyPathField, _keys, session.KeyPath);
        _keyPath = session.KeyPath;
        TerminalCombo.SelectedIndex = Math.Max(0, Array.IndexOf(TerminalTypes.All, session.Terminal));
        _terminalType = session.Terminal;
        if (session.Font.Length > 0 && !FontCombo.Items.Contains(session.Font))
        {
            FontCombo.Items.Add(session.Font); // not installed here: kept, the terminal falls back
        }

        FontCombo.SelectedItem = session.Font.Length > 0 ? session.Font : DefaultFontItem;
        FontSizeField.Text = session.FontSize > 0 ? session.FontSize.ToString(CultureInfo.InvariantCulture) : string.Empty;
        ShowTerminalColours(session.TerminalColours);
        KeepAliveField.Text = session.KeepAlive?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        CompressionCombo.SelectedIndex = session.Compression switch { null => 0, true => 1, false => 2 };
        OlderAlgorithmsCheck.IsChecked = session.OlderAlgorithms;
        EnvironmentField.Text = session.Environment;
        LoginCommandsField.Text = session.LoginCommands;
        FilesCommandField.Text = session.FilesCommand;
        SessionCommandsField.Text = session.Commands;
        SetFormForwards(session.Forwards);
        ProxyField.Text = session.Proxy;
        ProxyPasswordField.Clear();
        ShowJumpChoices(session.Name, session.Jump);
        WakeMacField.Text = session.WakeMac;
        WakeWaitField.Text = session.WakeWait?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        ForwardAgentCheck.IsChecked = session.ForwardAgent;
        AgentAllKeysCheck.IsChecked = session.ForwardAllAgentKeys;
        LogCheck.IsChecked = session.Log;
        UpdateAgentForwardingState();
        X11Field.Text = session.X11;
        DelegateKerberosCheck.IsChecked = session.DelegateKerberos;
        ShowAdvanced(session.Protocol == SessionProtocol.Rdp ||
            session.DelegateKerberos || session.KeepAlive is not null || session.Compression is not null || session.OlderAlgorithms || session.Environment.Length > 0 ||
            session.LoginCommands.Length > 0 || session.FilesCommand.Length > 0 || session.Commands.Length > 0 ||
            session.Forwards.Length > 0 || session.Proxy.Length > 0 || session.Jump.Length > 0 || session.ForwardAgent ||
            session.X11.Length > 0 || session.WakeMac.Length > 0 || session.WakeWait is not null);
        StartupCheck.IsChecked = session.Startup;
        OwnWindowCheck.IsChecked = session.OwnWindow;
        _passwordStateOf = session;
        UpdatePasswordState(session);
        ProxyPasswordRow.Look(); // also when the proxy is the same: Save may have kept a password for it
        GatewayPasswordRow.Look();
        UpdateHostKeyState();
        ApplyAuthVisibility();
        ApplyProtocolVisibility();
        _openingSaved = false;
        _formFilled = FormAsItStands(session.Name); // read back, so that it is written as Save reads the form
        _formLogin = _formFilled;
        if (s_copied.TryGetValue(session, out CopiedTab? from))
        {
            (_formFilled, _formLogin) = (from.Filled, from.Login);
        }

        RecordChanged?.Invoke(); // last: whether the tab is its session's is read from the fields
    }

    /// <summary>An empty form, on <c>key</c> when there is a default key file, else on <c>password</c> (PLAN.md 2.3).</summary>
    private void ClearForm()
    {
        ApplySavedSession(new SavedSession { Auth = Session.DefaultKeyFiles().Count > 0 ? SavedSessionAuth.Key : SavedSessionAuth.Password });
        SetLinkedSession(null);
        RecordChanged?.Invoke();
        _tabForwards = null;
        _forwardsBaseline = string.Empty;
        _forwardsBaselineSet = false;
        ShowMessage(string.Empty, "Dim");
    }

    /// <summary>The drawer's Edit: fills the form from a saved session, without connecting.</summary>
    public void EditSavedSession(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _editsSaved = true;
        _olderRefusal = string.Empty;
        LoadSavedSessions();
        ApplySavedSession(_savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase))
            ?? session);
        ShowMessage(string.Empty, "Dim"); // the form before this one may have left its own
        ShowForm();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            FormName.Focus();
            FormName.SelectAll();
        });
    }

    /// <summary>The drawer's New Session: an empty form, in that folder, host field first.</summary>
    public void StartNewSession(string folder)
    {
        _editsSaved = false;
        _olderRefusal = string.Empty;
        LoadSavedSessions();
        ClearForm();
        FormFolder.Text = folder;
        ShowForm();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => TargetField.Focus());
    }

    /// <summary>
    /// A saved session was renamed from <paramref name="from"/> to
    /// <paramref name="to"/>: this tab's jump host, and, when it is linked to the
    /// session, its name, form, title and record follow (PLAN.md 3.1). The tab's
    /// other fields stay: they are its connection.
    /// </summary>
    internal void SessionRenamed(string from, SavedSession to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.Length == 0 || to.Name.Length == 0)
        {
            return;
        }

        // Every tab, linked or not: a jump host by the old name is the new name now.
        bool jumps = string.Equals(FormJump(), from, StringComparison.OrdinalIgnoreCase);
        if (jumps)
        {
            ShowJumpChoices(FormName.Text.Trim(), to.Name);
        }

        _rdpSession = _rdpSession is { } rdp ? Follow(rdp) : null;
        _formFilled = Follow(_formFilled);
        _passwordStateOf = Follow(_passwordStateOf);
        _linkedSession = _linkedSession is { } own ? Follow(own) : null;
        if (_formSnapshot is { } snapshot)
        {
            _formSnapshot = snapshot with
            {
                Form = Follow(snapshot.Form),
                Filled = (Follow(snapshot.Filled.Form), snapshot.Filled.Login),
                Linked = snapshot.Linked is { } tab ? Follow(tab) : null,
                Rdp = snapshot.Rdp is { } last ? Follow(last) : null,
            };
        }

        SavedSession Follow(SavedSession session)
        {
            if (!string.Equals(session.Jump, from, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }

            jumps = true;
            return session with { Jump = to.Name };
        }

        if (_linkedSession is not { Name.Length: > 0 } linked ||
            !string.Equals(linked.Name, from, StringComparison.OrdinalIgnoreCase))
        {
            if (jumps)
            {
                RecordChanged?.Invoke(); // a typed tab records its jump host
            }

            return;
        }

        SetLinkedSession(to);
        if (string.Equals(FormName.Text.Trim(), from, StringComparison.OrdinalIgnoreCase))
        {
            FormName.Text = to.Name;
        }

        if (_formSnapshot is { } before)
        {
            SavedSession form = string.Equals(before.Form.Name, from, StringComparison.OrdinalIgnoreCase)
                ? before.Form with { Name = to.Name }
                : before.Form;
            SavedSession? linkedBefore = before.Linked is { Name.Length: > 0 } old &&
                string.Equals(old.Name, from, StringComparison.OrdinalIgnoreCase)
                ? to
                : before.Linked;
            _formSnapshot = before with { Form = form, Linked = linkedBefore };
        }

        FormTitle.Text = to.CardName;
        _dialog?.SetTitle(FormTitle.Text);
        if (string.Equals(_titleName, from, StringComparison.OrdinalIgnoreCase))
        {
            _titleName = to.Name;
        }

        RefreshTitle();
        RecordChanged?.Invoke();
    }

    private void FormSave_Click(object sender, RoutedEventArgs e)
    {
        if (SaveForm(keepPassword: false) && IsPending)
        {
            HideForm();
            SavedPending?.Invoke();
        }
    }

    private async void FormSaveConnect_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveForm(keepPassword: true))
        {
            return;
        }

        if (IsConnected)
        {
            // The save is done; replacing a live connection is asked first.
            AskReconnect();
            return;
        }

        // Save & Connect connects as Open does: the form closes at once, and
        // the tab carries progress, questions and failure (_connectFromForm is
        // also what decides where a question is asked).
        _connectFromForm = false;
        HideForm();
        if (IsPending)
        {
            ConnectRequested?.Invoke();
            return;
        }

        GoToOwnWindow();
        _ = await ConnectAsync();
    }

    /// <summary>A connect from the form takes a tab whose box is ticked to its own window (PLAN.md 7.2).</summary>
    private void GoToOwnWindow()
    {
        if (WantsOwnWindow && Window.GetWindow(this) is MainWindow window)
        {
            window.GiveOwnWindow(this);
        }
    }

    /// <summary>
    /// Writes what was changed in the form into the tab's session (renamed if the
    /// name changed) or, after New, the form as a new one, then the password
    /// (PLAN.md 3.1). The form then shows what was written. With
    /// <paramref name="keepPassword"/> the typed password stays for a connect.
    /// </summary>
    private bool SaveForm(bool keepPassword)
    {
        if (_savedReadOnly)
        {
            ShowMessage(SessionsUnread + _savedError, "Bad");
            return false;
        }

        string? originalName = _linkedSession is { Name.Length: > 0 } linked ? linked.Name : null;
        string name = FormName.Text.Trim();
        if (name.Length == 0)
        {
            if (!TryFormTarget(out string target, out string targetError))
            {
                ShowMessage(targetError, "Bad");
                return false;
            }

            name = UniqueName(SuggestedName(target));
            FormName.Text = name;
        }

        if (!TryReadFields(name, out SavedSession form, out string error))
        {
            ShowMessage(error, "Bad");
            return false;
        }

        LoadSavedSessions(); // the page or another tab may have changed the file
        // The file's own order is the drawer's order; _savedSessions is sorted
        // for the form's lists (PLAN.md 4.2).
        IReadOnlyList<SavedSession> before = _savedStore.LoadIfChanged().Sessions;
        var sessions = before.ToList();
        int index = originalName is null
            ? -1
            : sessions.FindIndex(item => string.Equals(item.Name, originalName, StringComparison.OrdinalIgnoreCase));
        bool savesPassword = form.Auth == SavedSessionAuth.Password &&
            SavePasswordCheck.IsChecked == true && PasswordField.Password.Length > 0;
        SavedSession session = form;
        if (index >= 0)
        {
            session = SessionMerge.Merge(sessions[index], _formFilled, form);
            if (savesPassword)
            {
                // A password typed to be saved is for the login the form shows,
                // whoever put it there and wherever the session went meanwhile.
                session = session with
                {
                    Host = form.Host,
                    Port = form.Port,
                    User = form.User,
                    AskUser = form.AskUser,
                    Auth = form.Auth,
                    KeyPath = form.KeyPath,
                    Jump = form.Protocol == SessionProtocol.Rdp ? form.Jump : session.Jump, // part of its password's name, as the gateway is
                    Rdp = session.Rdp with { Gateway = form.Rdp.Gateway, GatewayUser = form.Rdp.GatewayUser },
                };
            }
        }

        if (!SavedSession.TryValidate(session, _savedSessions.ToList(), out error))
        {
            if (FormCanConnect()) // if not, it has named the field and gone to it
            {
                ShowMessage(error, "Bad");
            }

            return false;
        }

        if (savesPassword &&
            (session.Protocol == SessionProtocol.Rdp ? session.User.Trim().Length == 0 : session.EffectiveUser.Length == 0))
        {
            // Saved passwords are kept per user@host; asking leaves no user.
            ShowMessage("a saved password needs a user", "Bad");
            UserField.Focus();
            return false;
        }

        (IReadOnlyList<SavedSession> ordered, int startupOrder) =
            SavedSessionStore.StartupForForm(sessions, originalName, session.Startup);
        sessions = [.. ordered];
        if (sessions.Where((_, i) => i != index).Any(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowMessage($"a saved session named '{session.Name}' already exists", "Bad");
            return false;
        }

        if (index < 0 && sessions.Count >= SavedSessionStore.MaxSessions)
        {
            ShowMessage("2,000 saved sessions is the limit", "Bad");
            return false;
        }

        SavedSession? original = index >= 0 ? sessions[index] : null;
        session = session with
        {
            StartupOrder = startupOrder,
            StartupActive = original is { StartupActive: true } && session.Startup,
        };

        if (index >= 0)
        {
            sessions[index] = session;
        }
        else
        {
            sessions.Add(session);
        }

        // A renamed jump host is renamed where it is used, in the same write
        // (V25): import already does that, and nothing else would say so until
        // the session through it failed to connect.
        if (originalName is { } previous && !string.Equals(previous, session.Name, StringComparison.OrdinalIgnoreCase))
        {
            for (int at = 0; at < sessions.Count; at++)
            {
                if (at != index && string.Equals(sessions[at].Jump, previous, StringComparison.OrdinalIgnoreCase))
                {
                    sessions[at] = sessions[at] with { Jump = session.Name };
                }
            }
        }

        try
        {
            _savedStore.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage($"saved sessions could not be written · {ex.Message}", "Bad");
            return false;
        }

        string? layoutsError = null;
        if (originalName is { } previousName && !string.Equals(previousName, session.Name, StringComparison.OrdinalIgnoreCase))
        {
            SessionWindows.Renamed(previousName, session.Name);

            // The open tabs follow the new name: their jump hosts, forms, pills
            // and records; a Duplicate has the link too, so it follows.
            foreach (MainWindow window in AppWindows.All)
            {
                HashSet<SessionView> views = [];
                foreach (IAppTab tab in window.Tabs.ToArray())
                {
                    if (tab is SessionView view)
                    {
                        views.Add(view);
                    }
                    else if (tab is FileView file)
                    {
                        // A file tab can outlive its terminal tab: the terminal is
                        // then no longer in Tabs, so follow it through the file tab.
                        views.Add(file.Terminal);
                    }
                }

                foreach (SessionView view in views)
                {
                    view.SessionRenamed(previousName, session);
                }
            }

            try
            {
                new SavedLayouts().SessionRenamed(previousName, session.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                layoutsError = ex.Message;
            }
        }

        string message = $"saved {session.Name}";
        try
        {
            SaveFormPassword(original, session, before, sessions);
        }
        catch (Win32Exception ex)
        {
            message = $"saved {session.Name}, but {ex.Message}";
        }

        if (session.Protocol == SessionProtocol.Ssh && _rdpView is null)
        {
            UseTerminalColours(session.TerminalColours); // as the session's other tabs do
        }

        if (IsConnected)
        {
            if (session.Protocol == SessionProtocol.Rdp || _rdpView is not null)
            {
                message += " · in use at the next connect"; // a remote desktop has no font
            }
            else
            {
                // As the message says (review F044).
                _font = session.Font;
                _fontSize = session.FontSize;
                ApplyTerminalFont();
                bool newCommand = _session is { } live && live.FilesCommand != session.FilesCommand;
                if (newCommand)
                {
                    // Files (SFTP) opens a channel of its own: no reason to end the shell for it. An open file tab keeps the old one's.
                    _session!.FilesCommand = session.FilesCommand;
                }

                message += $" · the font{(newCommand ? ", colours and the files command" : " and colours")} change now, the rest at the next connect";
            }
        }

        if (layoutsError is not null)
        {
            // The session is saved all the same; only its layouts keep the old name.
            message += message.Contains(", but ", StringComparison.Ordinal)
                ? $" · the layouts keep the old name · {layoutsError}"
                : $", but the layouts keep the old name · {layoutsError}";
        }

        bool forwardsEdited = session.Protocol == SessionProtocol.Ssh && form.Forwards != _formFilled.Forwards;
        if (_forwardsBaselineSet && (forwardsEdited || original is null))
        {
            _forwardsBaseline = form.Forwards;
        }

        if (forwardsEdited)
        {
            _savedForwards = [.. _formForwards];
            if (!IsConnected && !IsConnecting)
            {
                TakeSavedForwards();
            }
        }

        LoadSavedSessions();
        ShowSaved(
            _savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase)) ?? session,
            form,
            keepPassword);
        if (_formSnapshot is not null)
        {
            // Cancel after Save keeps what was saved.
            _formSnapshot = (_formFilled, (_formFilled, _formLogin), _linkedSession, session.Protocol == SessionProtocol.Rdp ? session : null);
            RecordChanged?.Invoke(); // the one that filling the form raised came before this
        }

        TabForwardsChanged?.Invoke();
        MainWindow.RefreshColours(); // the session's other tabs too

        FormTitle.Text = session.CardName;
        ShowMessage(message, message.Contains(", but ", StringComparison.Ordinal) ? "Bad" : "Dim");
        return true;
    }

    /// <summary>
    /// The form after Save: the session as it was written, with the tab's own
    /// forwards and the user typed in its terminal. For Save &amp; Connect the typed
    /// passwords stay, when they are for the login that <paramref name="form"/> showed.
    /// </summary>
    private void ShowSaved(SavedSession session, SavedSession form, bool keepPassword)
    {
        string typed = PasswordField.Password;
        string proxyTyped = ProxyPasswordField.Password;
        string gatewayTyped = GatewayPasswordField.Password;
        (bool passphrase, string keyPath) = (_passphraseMode, _keyPath);
        ApplySavedSession(session);
        SyncFormForwards();
        if (session is { Protocol: SessionProtocol.Ssh, AskUser: true, User.Length: 0 } && form.User.Length > 0)
        {
            // Not asked for again when this tab reconnects.
            UserField.Text = form.User;
            _formFilled = _formFilled with { User = form.User };
            if (!IsConnected)
            {
                _titleUser = form.User;
                RefreshTitle();
            }
        }

        if (!keepPassword)
        {
            return;
        }

        if (typed.Length > 0 &&
            string.Equals(CredentialTargetOf(_formFilled), CredentialTargetOf(form), StringComparison.OrdinalIgnoreCase))
        {
            if ((_formFilled.Auth, _formFilled.KeyPath) != (form.Auth, form.KeyPath))
            {
                // This connect logs in with what was typed, so with the method it was typed for.
                AuthCombo.SelectedIndex = (int)form.Auth;
                ChooseKey(KeyPathField, _keys, form.KeyPath);
                _formFilled = _formFilled with { Auth = form.Auth, KeyPath = form.KeyPath };
            }

            if (passphrase)
            {
                (_passphraseMode, _keyPath) = (true, keyPath);
                ApplyAuthVisibility();
            }

            PasswordField.Password = typed;
        }

        if (_formFilled.Proxy == form.Proxy)
        {
            ProxyPasswordField.Password = proxyTyped;
        }

        if (string.Equals(_formFilled.GatewayCredentialTarget, form.GatewayCredentialTarget, StringComparison.OrdinalIgnoreCase))
        {
            GatewayPasswordField.Password = gatewayTyped;
        }
    }

    private static string SuggestedName(string target)
    {
        string name;
        try
        {
            (string user, string host, _) = Session.ParseTarget(target);
            name = $"{user}@{host}";
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            name = target.Trim().TrimStart('@');
        }

        name = name.Length == 0 ? "session" : name;
        return name.Length > 60 ? name[..60] : name;
    }

    private string UniqueName(string name)
    {
        string baseName = name.Length > 55 ? name[..55] : name;
        string candidate = baseName;
        for (int suffix = 2; _savedSessions.Any(
                 session => string.Equals(session.Name, candidate, StringComparison.OrdinalIgnoreCase));
             suffix++)
        {
            candidate = $"{baseName} ({suffix})";
        }

        return candidate;
    }

    /// <summary>
    /// The saved session's name for tabs.json; empty for a typed tab, a shared shell, or a tab
    /// whose unsaved edits go to another host or port than the session's (PLAN.md 3.1).
    /// </summary>
    public string RecordSessionName
    {
        get
        {
            if (IsSharedShell || _linkedSession is not { Name.Length: > 0 } linked)
            {
                return string.Empty;
            }

            (SavedSession form, SavedSession login) = _formSnapshot is { } before
                ? (before.Form, before.Filled.Login)
                : (FormAsItStands(string.Empty), _formLogin);
            return IsAt(login, form.Host, form.Port) ? linked.Name : string.Empty;
        }
    }

    /// <summary>
    /// The saved session a tab is linked to, a shared shell too: the record
    /// marks a Duplicate with it (PLAN.md 3.6).
    /// </summary>
    internal string LinkedSessionName =>
        _linkedSession is { Name.Length: > 0 } linked ? linked.Name : string.Empty;

    private void LoadRecent()
    {
        foreach (string target in RecentTargets.Load())
        {
            _recent.Add(target);
        }
    }

    /// <summary>Not on the window's thread, which would wait for the disk at every connect.</summary>
    private async void AddRecent(string target)
    {
        RecordSavedSessionConnected();
        List<string> shown = [.. _recent];
        List<string> recent = await Task.Run(() => RecentTargets.Add(target, shown));
        string typed = TargetField.Text;
        _recent.Clear();
        foreach (string item in recent)
        {
            _recent.Add(item);
        }

        TargetField.Text = typed;
    }

    /// <summary>A saved session connected: the taskbar's Recent list has it first (PLAN.md 7).</summary>
    private void RecordSavedSessionConnected()
    {
        if (_linkedSession is { Name.Length: > 0 } savedSession && !IsOneOff)
        {
            JumpListBuilder.RecordConnected(savedSession.Name);
        }
    }
}
