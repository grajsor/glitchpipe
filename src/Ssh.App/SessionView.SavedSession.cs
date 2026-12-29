using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Ssh.App;

public partial class SessionView
{
    /// <summary>Unsaved edits connected the tab to another host or port, so it is titled like a typed target (PLAN.md 3.1).</summary>
    private bool IsOneOff =>
        _linkedSession is { Name.Length: > 0 } linked && _titleHost.Length > 0 && !IsAt(linked, _titleHost, _titlePort);

    private static bool IsAt(SavedSession session, string host, int port) =>
        session.Port == port && string.Equals(session.Host.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The one place that links a tab to a saved session. It also gives the pill its colour.</summary>
    private void SetLinkedSession(SavedSession? session, string? colourOnScreen = null)
    {
        _linkedSession = session;
        _colourName = session is null ? string.Empty : colourOnScreen ?? _savedStore.ColourOf(session);
        RefreshTitle();
    }

    /// <summary>
    /// The copy keeps the session's name, and so its saved password, while the target is unchanged. Null when the form
    /// cannot connect.
    /// </summary>
    public (SavedSession? Settings, LoginReuse? Reuse) DuplicateSettings()
    {
        if (!TryReadForm("tab", out SavedSession session, out _))
        {
            // A user with an @ cannot be saved, but it connects.
            if (FormIsRdp || !TryFormTarget(out _, out _))
            {
                return (null, null);
            }

            session = FormAsItStands("tab");
        }

        if (session.Protocol == SessionProtocol.Rdp)
        {
            // The saved password belongs to the session, so the copy asks for the RDP password again.
            return (session with { Name = string.Empty }, null);
        }

        if (_tabForwards is { } tabForwards)
        {
            // The copy starts with the tab's live forwards, not the saved ones.
            session = session with { Forwards = string.Join('\n', tabForwards.Select(forward => forward.ToLine())) };
        }

        bool same = _linkedSession is { } linked &&
            string.Equals(linked.Target, session.Target, StringComparison.OrdinalIgnoreCase);
        session = session with { Name = same ? _linkedSession!.Name : string.Empty };

        // Unsaved edits in this form are unsaved edits in the copy too.
        SavedSession filled = session.Forwards == FormForwardsText ? _formFilled : _formFilled with { Forwards = session.Forwards };
        _forwardsGroup ??= new ForwardsGroup { Owner = this };
        s_copied.Add(session, new CopiedTab(filled, _formLogin, _forwardsGroup));
        return (session, _loginReuse);
    }

    private const string SessionsUnread = "saved sessions could not be read · ";

    /// <summary>
    /// Reads the sessions for the folder list, jump hosts and name checks. A file that cannot be read turns Save off,
    /// and the drawer says why (PLAN.md 4.1).
    /// </summary>
    private void LoadSavedSessions()
    {
        SavedSessionLoadResult result = _savedStore.LoadIfChanged();
        if (!ReferenceEquals(result, _shownSaved))
        {
            // The cache returns the same result while the file is unchanged, so the list is not refilled. Refilling
            // 2,000 sessions takes about 40 ms.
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
            TabTitle = NoName;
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
            FontCombo.Items.Add(session.Font); // not installed here: kept, and the terminal falls back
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
        ProxyPasswordRow.Look(); // even if unchanged, as Save may have kept a password for it
        GatewayPasswordRow.Look();
        UpdateHostKeyState();
        ApplyAuthVisibility();
        ApplyProtocolVisibility();
        _openingSaved = false;
        _formFilled = FormAsItStands(session.Name); // read back, so it matches how Save reads the form
        _formLogin = _formFilled;
        if (s_copied.TryGetValue(session, out CopiedTab? from))
        {
            (_formFilled, _formLogin) = (from.Filled, from.Login);
        }

        RecordChanged?.Invoke(); // last, as it reads the fields
    }

    /// <summary>Picks <c>key</c> if there is a default key file, else <c>password</c> (PLAN.md 2.3).</summary>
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

    /// <summary>The drawer's Edit fills the form and does not connect.</summary>
    public void EditSavedSession(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _editsSaved = true;
        _olderRefusal = string.Empty;
        LoadSavedSessions();
        ApplySavedSession(_savedSessions.FirstOrDefault(item => string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase))
            ?? session);
        ShowMessage(string.Empty, "Dim"); // an earlier message must not stay
        ShowForm();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            FormName.Focus();
            FormName.SelectAll();
        });
    }

    /// <summary>The drawer's New Session: an empty form in that folder, starting at the host field.</summary>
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
    /// Every tab's jump host follows the rename. A tab linked to the session also updates its name, form, title and
    /// record (PLAN.md 3.1). The other fields stay, as they are its connection.
    /// </summary>
    internal void SessionRenamed(string from, SavedSession to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.Length == 0 || to.Name.Length == 0)
        {
            return;
        }

        // This applies to every tab: a jump host with the old name now has the new one.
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

    private void FormSaveConnect_Click(object sender, RoutedEventArgs e) =>
        WatchAction(FormSaveConnect_ClickAsync(sender, e), "connecting");

    private async Task FormSaveConnect_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (!SaveForm(keepPassword: true))
        {
            return;
        }

        if (IsConnected)
        {
            // The save is done, and replacing a live connection is asked first.
            AskReconnect();
            return;
        }

        // This connects as Open does: the form closes at once, and the tab shows progress and failure. _connectFromForm
        // also decides where questions are asked.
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

    /// <summary>Moves the tab to its own window after a connect from the form, if the box is ticked (PLAN.md 7.2).</summary>
    private void GoToOwnWindow()
    {
        if (WantsOwnWindow && Window.GetWindow(this) is MainWindow window)
        {
            window.GiveOwnWindow(this);
        }
    }

    /// <summary>
    /// Saves into the tab's session, or as a new one after New (PLAN.md 3.1). <paramref name="keepPassword"/> keeps the
    /// typed password for a connect.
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

        LoadSavedSessions(); // another tab may have changed the file
        // The file's order is the drawer's order. _savedSessions is sorted for the form's lists (PLAN.md 4.2).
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
                // A password being saved is for the login the form shows, even if the session has changed in the
                // meantime.
                session = session with
                {
                    Host = form.Host,
                    Port = form.Port,
                    User = form.User,
                    AskUser = form.AskUser,
                    Auth = form.Auth,
                    KeyPath = form.KeyPath,
                    Jump = form.Protocol == SessionProtocol.Rdp ? form.Jump : session.Jump, // part of the password's name, like the gateway
                    Rdp = session.Rdp with { Gateway = form.Rdp.Gateway, GatewayUser = form.Rdp.GatewayUser },
                };
            }
        }

        if (!SavedSession.TryValidate(session, _savedSessions.ToList(), out error))
        {
            if (FormCanConnect()) // if it failed, it already showed the field
            {
                ShowMessage(error, "Bad");
            }

            return false;
        }

        if (savesPassword &&
            (session.Protocol == SessionProtocol.Rdp ? session.User.Trim().Length == 0 : session.EffectiveUser.Length == 0))
        {
            // Passwords are saved per user@host, and a user who is asked for is empty.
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

        // A renamed jump host is renamed where it is used, in the same write, as import does. Else connects through it
        // would fail later.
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

            // Open tabs follow the new name, a Duplicate too, as it has the link.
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
                        // A file tab can stay open after its terminal tab has left Tabs, so the terminal is found
                        // through it.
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
                _font = session.Font;
                _fontSize = session.FontSize;
                ApplyTerminalFont();
                bool newCommand = _session is { } live && live.FilesCommand != session.FilesCommand;
                if (newCommand)
                {
                    // Files (SFTP) uses its own channel, so the shell need not end. An open file tab keeps the old
                    // command.
                    _session!.FilesCommand = session.FilesCommand;
                }

                message += $" · the font{(newCommand ? ", colours and the files command" : " and colours")} change now, the rest at the next connect";
            }
        }

        if (layoutsError is not null)
        {
            // The session is saved, and only its layouts keep the old name.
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
            RecordChanged?.Invoke(); // the event raised while filling the form came too early
        }

        TabForwardsChanged?.Invoke();
        MainWindow.RefreshColours(); // the session's other tabs too

        FormTitle.Text = session.CardName;
        ShowMessage(message, message.Contains(", but ", StringComparison.Ordinal) ? "Bad" : "Dim");
        return true;
    }

    /// <summary>
    /// Refills the form after Save, keeping the tab's forwards and the user typed in the terminal. With
    /// <paramref name="keepPassword"/>, typed passwords stay if they are still for the login that
    /// <paramref name="form"/> showed.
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
            // The tab does not ask for the user again when it reconnects.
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
                // This connect uses the typed password, so it must use the method it was typed for.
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
    /// The session name for tabs.json. It is empty for a typed tab, a shared shell, or unsaved edits to another host or
    /// port (PLAN.md 3.1).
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

    /// <summary>The linked session, also for a shared shell. The record marks a Duplicate with it (PLAN.md 3.6).</summary>
    internal string LinkedSessionName =>
        _linkedSession is { Name.Length: > 0 } linked ? linked.Name : string.Empty;

    private void LoadRecent()
    {
        foreach (string target in RecentTargets.Load())
        {
            _recent.Add(target);
        }
    }

    /// <summary>Saved off the UI thread, which would otherwise wait for the disk at every connect.</summary>
    private void AddRecent(string target) =>
        Faults.Quiet(AddRecentAsync(target), "the recent targets");

    private async Task AddRecentAsync(string target)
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

    /// <summary>Puts the connected session first in the taskbar's Recent list (PLAN.md 7).</summary>
    private void RecordSavedSessionConnected()
    {
        if (_linkedSession is { Name.Length: > 0 } savedSession && !IsOneOff)
        {
            JumpListBuilder.RecordConnected(savedSession.Name);
        }
    }
}
