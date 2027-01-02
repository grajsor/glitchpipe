using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

public partial class SessionView
{
    /// <summary>An unknown terminal colours word that filled the form. It is kept until a scheme is chosen.</summary>
    private string _unknownTerminalColours = string.Empty;

    /// <summary>It is not a string, because a session may be called "none".</summary>
    private readonly ComboBoxItem _noJump = new() { Content = "none" };

    /// <summary>What the jump list was filled from, and which session it leaves out.</summary>
    private SavedSessionLoadResult? _jumpsOf;
    private string? _jumpsWithout;

    private bool _fontsFilled;

    public void FocusTarget()
    {
        TargetField.Focus();
    }

    /// <summary>The field that is waiting gets the keyboard, else Connect does.</summary>
    private void AfterFailure()
    {
        if (_askedField is { } field && FocusAsked(field))
        {
            return;
        }

        _ = ConnectButton.Focus();
    }

    /// <summary>
    /// Deferred, because WPF cannot focus a control that is not shown: the terminal may still cover the connect screen.
    /// A queued <see cref="RefreshFocus"/> could also move the focus to the target.
    /// </summary>
    private void AskIn(Control field)
    {
        _askedField = field;
        if (_stateWord.Length == 0)
        {
            SetBadge("asks", WarnBrush);
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsClosed || !IsActive || IsConnected || IsConnecting || !ReferenceEquals(_askedField, field))
            {
                return;
            }

            FocusAsked(field);
        });
    }

    private static bool FocusAsked(Control field)
    {
        if (!field.IsVisible || !field.IsEnabled)
        {
            return false;
        }

        field.Focus();
        _ = Keyboard.Focus(field);
        return true;
    }

    private void ShowConnectScreen()
    {
        if (IsConnected || IsConnecting)
        {
            return;
        }

        if (_dialog is null)
        {
            // Typed passwords are not kept for a later attempt to send (PLAN.md 2.4).
            PasswordField.Clear();
            ProxyPasswordField.Clear();
            GatewayPasswordField.Clear();
            ForgetRdpGatewayLogin();
            EndWithoutDialog();
            return;
        }

        TerminalCard.Visibility = Visibility.Collapsed;
        RdpCard.Visibility = Visibility.Collapsed;
        ShowForm();
    }

    /// <summary>The modal form hides while a header prompt needs the main window.</summary>
    private void SuspendDialogForPrompt()
    {
        if (!Dispatcher.CheckAccess())
        {
            InvokeUnlessClosing(SuspendDialogForPrompt);
            return;
        }

        if (_dialog is { IsLoaded: true } dialog && !dialog.IsSuspended)
        {
            _dialogSuspendedForPrompt = true;
            dialog.SuspendForPrompt();
        }
    }

    internal void ResumeDialogAfterPrompt()
    {
        if (!Dispatcher.CheckAccess())
        {
            InvokeUnlessClosing(ResumeDialogAfterPrompt);
            return;
        }

        if (_dialogSuspendedForPrompt)
        {
            _dialogSuspendedForPrompt = false;
            _dialog?.ResumeAfterPrompt();
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _dialog?.ComeForward());
        }
    }

    /// <summary>The elements are the same, so fields and handlers stay valid.</summary>
    internal void ShowForm()
    {
        if (IsLocal)
        {
            // A local tab has no form. Its one setting is the program (PLAN.md 3.15).
            LocalEditRequested?.Invoke();
            return;
        }

        if (_dialog is { } already)
        {
            ShowPhase(); // a connect from it has just ended, so it can be used again
            already.ComeForward();
            return;
        }

        LoadSavedSessions();
        FillForm();
        Window? owner = OwnerWindow ?? Window.GetWindow(this);
        if (owner is null)
        {
            ShowPhase();
            ConnectScreen.Visibility = Visibility.Visible;
            return;
        }

        if (ConnectScreen.Parent is Panel parent)
        {
            parent.Children.Remove(ConnectScreen);
        }

        _connectFromForm = false; // nothing has been connected from this form yet
        _ranRdpBeforeForm = _ranRdp;
        _formIsEdit = !IsPending; // the tab keeps its settings until Connect or Save
        bool atOlder = _olderRefusal.Length > 0 && !IsConnected && !FormIsRdp && OlderAlgorithmsCheck.IsChecked != true;
        if (atOlder)
        {
            ShowAdvanced(true);
            ShowMessage(_olderRefusal, "Bad");
        }

        ConnectScreen.Visibility = Visibility.Visible;
        FormTitle.Visibility = Visibility.Collapsed;
        var dialog = new ModalDialog(owner, ConnectScreen, FormTitle.Text, "ConnectDialog") { SkipsHeldKey = true }; // Enter may have opened it
        dialog.Cancelled += OnDialogCancelled;
        _dialog = dialog;
        ShowPhase(); // the ways on go behind the form
        if (_savedReadOnly)
        {
            ShowMessage(SessionsUnread + _savedError, "Bad"); // why Save is off
        }

        if (_saveWaiting)
        {
            ShowMessage(MovingPasswords, "Dim"); // a Save's passwords are still moving
        }

        dialog.ShowOver();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsFormShown && !IsClosed)
            {
                Control entry = atOlder ? OlderAlgorithmsCheck : FormName.Text.Trim().Length == 0 ? (Control)TargetField : FormName;
                if (_saveWaiting)
                {
                    // The form is locked; it takes the keyboard when the wait ends.
                    _focusBeforeLock = entry;
                    _focusAfterLock = null;
                    _lockDialog = _dialog;
                }

                entry.Focus();
            }
        });
    }

    internal void HideForm()
    {
        ModalDialog? dialog = _dialog;
        _dialog = null;
        _formIsEdit = false;

        if (dialog is not null)
        {
            if (_editorCard is { } card)
            {
                EndForwardsEditor(dialog, card, done: false);
            }

            dialog.Cancelled -= OnDialogCancelled;
            dialog.CloseForm();
        }

        if (ConnectScreen.Parent is null)
        {
            Surface.Children.Insert(0, ConnectScreen);
        }

        FormTitle.Visibility = Visibility.Visible;
        ConnectScreen.Visibility = Visibility.Collapsed;
    }

    private void OnDialogCancelled()
    {
        if (IsConnecting)
        {
            CancelConnect();
        }

        if (_reconnectQuestion is { } question && Window.GetWindow(this) is MainWindow window)
        {
            window.RemoveQuestion(question);
        }

        _reconnectQuestion = null;
        bool edited = _formIsEdit;
        HideForm();
        if (edited)
        {
            SavedSession own = _own.Form;
            _rdpSession = _own.Rdp; // a failed Connect in the form had put its own there
            _keyPath = own.KeyPath;
            _askedField = null;
            TitleFrom(own);
            if (!IsConnected)
            {
                // And its font and colours into the terminal.
                _font = own.Font;
                _fontSize = own.FontSize;
                UseTerminalColours(own.TerminalColours);
                ApplyTerminalFont();
            }

            RecordChanged?.Invoke();
        }

        // Nothing typed before Cancel is sent later, and no passphrase question stays open.
        _passphraseMode = false;
        PasswordField.Clear();
        ProxyPasswordField.Clear();
        GatewayPasswordField.Clear();
        if (!IsConnected && !IsPending)
        {
            _ranRdp = _ranRdpBeforeForm;
            if (_life.Phase == TabPhase.Idle)
            {
                _life.Ended(); // a tab that never connected gets the ways on too
            }

            ShowPhase(cancelled: IsConnecting);
            _endSaid = true;
            if (!IsRdp)
            {
                RefreshFocus(); // the terminal says press r: r works after Cancel too (PLAN.md 3.7)
            }
        }

        FormCancelled?.Invoke();
    }

    /// <summary>A connected tab keeps the address it is connected to; its name follows the session.</summary>
    private void TitleFrom(SavedSession session)
    {
        if (!IsConnected)
        {
            _titleUser = SavedSession.EffectiveUserOf(session.User, session.AskUser);
            _titleHost = session.Host;
            _titlePort = session.Port;
        }

        _titleName = session.Name;
        RefreshTitle();
        if (_titleHost.Length == 0)
        {
            TabTitle = NoName;
        }
    }

    /// <summary>The form is open and the running connect did not come from it, so it stays with what was typed (PLAN.md 3.1).</summary>
    private bool FormStays => IsFormShown && !_connectFromForm;

    private void CancelDialog_Click(object sender, RoutedEventArgs e) => _dialog?.RequestCancel();

    /// <summary>Opens the form for a files command that failed.</summary>
    internal void ShowFilesCommand()
    {
        ShowForm();
        ShowAdvanced(true);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            FilesCommandField.Focus();
            FilesCommandNote.BringIntoView(); // the row under it, so that the field is not cut
        });
    }

    /// <summary>
    /// The wheel scrolls the form here. On a closed drop-down with the keyboard it would pick another command, one that
    /// runs as root.
    /// </summary>
    private void FilesCommandField_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!FilesCommandField.IsDropDownOpen)
        {
            e.Handled = true;
            ((UIElement)FilesCommandField.Parent).RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        }
    }

    private void TargetField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SplitTargetField();
        UpdateHostKeyState();
    }

    private void PortField_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateHostKeyState();

    /// <summary>
    /// Shows the key types <c>known_hosts</c> holds for the form's host and port, or that an RDP certificate is pinned
    /// through the jump host, with Forget (PLAN.md 3.1). Hidden when neither.
    /// </summary>
    private void UpdateHostKeyState()
    {
        if (HostKeyStateRow is null)
        {
            return;
        }

        string known = string.Empty;
        try
        {
            if (TryPinnedTarget(out string rdpHost, out int rdpPort, out string jumpHost, out int jumpPort))
            {
                known = new RdpPins(RdpPins.DefaultPath).Find(rdpHost, rdpPort, jumpHost, jumpPort, wait: TimeSpan.Zero) is null ? string.Empty : "certificate known";
            }
            else if (TryHostKeyTarget(out string host, out int port) &&
                KnownHosts.For(KnownHostsPath).KnownTypes(host, port, wait: false) is { Count: > 0 } types)
            {
                known = "host keys known · " + string.Join(", ", types.Select(Session.FriendlyKeyType).Order(StringComparer.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file cannot be read just now, so nothing is said, as with no entries.
        }

        string forget = FormIsRdp ? ForgetCertificate : "Forget Host Keys";
        ForgetHostKeysButton.Content = forget.Replace("get", "_get", StringComparison.Ordinal);
        AutomationProperties.SetName(ForgetHostKeysButton, forget);
        HostKeyState.Text = known;
        HostKeyStateRow.Visibility = known.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal const string ForgetCertificate = "Forget Certificate";

    /// <summary>The address an RDP certificate is pinned under (PLAN.md 3.13).</summary>
    private bool TryPinnedTarget(out string host, out int port, out string jumpHost, out int jumpPort)
    {
        host = jumpHost = string.Empty;
        port = jumpPort = 0;
        string name = FormJump();
        if (!FormIsRdp || !TryFormTarget(out string target, out _, split: false) ||
            _savedSessions.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } jump)
        {
            return false;
        }

        try
        {
            (_, host, port) = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]);
            (_, jumpHost, jumpPort) = Session.ParseTarget("user" + jump.Target[jump.Target.LastIndexOf('@')..]);
            return true;
        }
        catch (SshConnectException)
        {
            return false;
        }
    }

    /// <summary>False when the form names no host and port.</summary>
    private bool TryHostKeyTarget(out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (FormIsRdp || !TryFormTarget(out string target, out _, split: false))
        {
            return false;
        }

        try
        {
            (_, host, port) = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]); // the user is empty here if it will be asked
            return true;
        }
        catch (SshConnectException)
        {
            return false;
        }
    }

    /// <summary>Forgets the certificate, or every entry for the host and port, at once.</summary>
    private void ForgetHostKeysButton_Click(object sender, RoutedEventArgs e) =>
        WatchAction(ForgetHostKeysButton_ClickAsync(sender, e), "forgetting the host key");

    private async Task ForgetHostKeysButton_ClickAsync(object sender, RoutedEventArgs e)
    {
        string path = KnownHostsPath;
        Action forget;
        if (TryPinnedTarget(out string rdpHost, out int rdpPort, out string jumpHost, out int jumpPort))
        {
            path = RdpPins.DefaultPath;
            forget = () => new RdpPins(path).Remove(rdpHost, rdpPort, jumpHost, jumpPort);
        }
        else if (TryHostKeyTarget(out string host, out int port))
        {
            forget = () => KnownHosts.For(path).Remove(host, port);
        }
        else
        {
            return;
        }

        try
        {
            await Task.Run(forget); // as Replace: it may wait for the file
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"{(FormIsRdp ? "rdp_known_hosts" : "known_hosts")} could not be written: {ex.Message}", "Bad");
            return;
        }

        UpdateHostKeyState();
    }

    private void TerminalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _terminalType = (TerminalCombo.SelectedItem as ComboBoxItem)?.Content as string ?? TerminalTypes.Default;

    /// <summary>
    /// Splits <c>user@host[:port]</c> or <c>host:port</c>, typed or picked from the recent targets, into the form's
    /// fields.
    /// </summary>
    private string? SplitTargetField(bool picked = false)
    {
        string text = TargetField.Text.Trim();
        if (text.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            text = text["ssh://".Length..];
            TargetField.Text = text;
        }

        int at = text.LastIndexOf('@');
        string rest = text[(at + 1)..];
        bool hasPort = rest.Count(c => c == ':') == 1 || rest.Contains("]:", StringComparison.Ordinal);
        if (at < 0 && !hasPort && !rest.StartsWith('['))
        {
            return null;
        }

        if (at > 0 && text[..at].Contains(':', StringComparison.Ordinal))
        {
            return "a password cannot go in the host field · type it in the password box";
        }

        try
        {
            (string user, string host, int port) = Session.ParseTarget(at < 0 ? "user@" + text : text);
            if (at >= 0)
            {
                UserField.Text = user;
            }

            TargetField.Text = host;
            if (hasPort || (picked && !FormIsRdp))
            {
                PortField.Text = port.ToString(CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or SshConnectException)
        {
            // Left as typed; connecting says what is wrong.
        }

        return null;
    }

    /// <summary>An empty user means the Windows user, as in ssh. When the user is to be asked, the result is <c>@host[:port]</c>.</summary>
    private bool TryFormTarget(out string target, out string error, bool split = true)
    {
        target = string.Empty;
        if (split && SplitTargetField() is { } refused)
        {
            error = refused;
            return false;
        }

        int port = 0;
        _ = int.TryParse(PortField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port);
        return TryTarget(new SavedSession
        {
            Host = TargetField.Text,
            Port = port,
            User = UserField.Text,
            AskUser = UserModeCombo.SelectedIndex == 1,
        }, out target, out error);
    }

    /// <summary>The form's settings, its host field split. If that field is refused, the form says why.</summary>
    private bool TryFormSettings(out SavedSession settings)
    {
        if (SplitTargetField() is { } reason)
        {
            ShowMessage(reason, "Bad");
            if (!FormIsRdp)
            {
                TargetField.Focus();
            }

            settings = new SavedSession();
            return false;
        }

        settings = FormAsItStands(FormName.Text.Trim());
        return true;
    }

    /// <summary>The form as a saved session named <paramref name="name"/>, with only the host and port checked.</summary>
    private bool TryReadFields(string name, out SavedSession session, out string error)
    {
        session = new SavedSession();
        if (!TryFormTarget(out string target, out error))
        {
            return false;
        }

        (_, string host, int port) = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]);
        session = FormSession(name, host, port);
        return true;
    }

    /// <summary>Fills the open form from the tab's record. It clears no password box.</summary>
    private void FillForm()
    {
        _openingSaved = true;
        SavedSession own = _own.Form;
        ProtocolCombo.SelectedIndex = (int)own.Protocol;
        _sshMethod = null;
        RdpClipboardCheck.IsChecked = own.Rdp.Clipboard;
        RdpDrivesCheck.IsChecked = own.Rdp.Drives;
        RdpPrintersCheck.IsChecked = own.Rdp.Printers;
        RdpSmartCardsCheck.IsChecked = own.Rdp.SmartCards;
        RdpAudioCombo.SelectedIndex = (int)own.Rdp.Audio;
        RdpKeysCombo.SelectedIndex = (int)own.Rdp.Keys;
        RdpLeaveKeysCheck.IsChecked = own.Rdp.LeaveKeys;
        GatewayField.Text = own.Rdp.Gateway;
        GatewayUserField.Text = own.Rdp.GatewayUser;
        FormTitle.Text = own.Name.Length > 0 ? own.CardName : "new connection";
        _dialog?.SetTitle(FormTitle.Text);
        FormName.Text = own.Name;
        FormFolder.Text = own.Folder;
        FormColour.SelectedIndex = own.Colour.Length == 0 ? 0 : SessionColours.Names.ToList().IndexOf(own.Colour) + 1;
        TargetField.Text = own.Host;
        PortField.Text = own.Port.ToString(CultureInfo.InvariantCulture);
        UserField.Text = own.User;
        UserModeCombo.SelectedIndex = own.AskUser ? 1 : 0;
        AuthCombo.SelectedIndex = (int)own.Auth;
        RefreshKeys();
        ChooseKey(KeyPathField, _keys, own.KeyPath);
        TerminalCombo.SelectedIndex = Math.Max(0, Array.IndexOf(TerminalTypes.All, own.Terminal));
        _terminalType = own.Terminal;
        if (own.Font.Length > 0 && !FontCombo.Items.Contains(own.Font))
        {
            FontCombo.Items.Add(own.Font); // not installed here: kept, and the terminal falls back
        }

        FontCombo.SelectedItem = own.Font.Length > 0 ? own.Font : DefaultFontItem;
        FontSizeField.Text = own.FontSize > 0 ? own.FontSize.ToString(CultureInfo.InvariantCulture) : string.Empty;
        ShowTerminalColours(own.TerminalColours);
        KeepAliveField.Text = own.KeepAlive?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        CompressionCombo.SelectedIndex = own.Compression switch { null => 0, true => 1, false => 2 };
        OlderAlgorithmsCheck.IsChecked = own.OlderAlgorithms;
        EnvironmentField.Text = own.Environment;
        LoginCommandsField.Text = own.LoginCommands;
        FilesCommandField.Text = own.FilesCommand;
        SessionCommandsField.Text = own.Commands;
        SetFormForwards(own.Forwards);
        ProxyField.Text = own.Proxy;
        _jumpsOf = null;
        ShowJumpChoices(own.Name, own.Jump);
        WakeMacField.Text = own.WakeMac;
        WakeWaitField.Text = own.WakeWait?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        ForwardAgentCheck.IsChecked = own.ForwardAgent;
        AgentAllKeysCheck.IsChecked = own.ForwardAllAgentKeys;
        LogCheck.IsChecked = own.Log;
        UpdateAgentForwardingState();
        X11Field.Text = own.X11;
        DelegateKerberosCheck.IsChecked = own.DelegateKerberos;
        ShowAdvanced(own.Protocol == SessionProtocol.Rdp ||
            own.DelegateKerberos || own.KeepAlive is not null || own.Compression is not null || own.OlderAlgorithms || own.Environment.Length > 0 ||
            own.LoginCommands.Length > 0 || own.FilesCommand.Length > 0 || own.Commands.Length > 0 ||
            own.Forwards.Length > 0 || own.Proxy.Length > 0 || own.Jump.Length > 0 || own.ForwardAgent ||
            own.X11.Length > 0 || own.WakeMac.Length > 0 || own.WakeWait is not null);
        StartupCheck.IsChecked = own.Startup;
        OwnWindowCheck.IsChecked = own.OwnWindow;
        (_formFilled, _formLogin) = (_own.Filled, _own.Login);
        UpdatePasswordState(_linkedSession ?? new SavedSession());
        ProxyPasswordRow.Look(); // even if unchanged, as Save may have kept a password for it
        GatewayPasswordRow.Look();
        UpdateHostKeyState();
        ApplyAuthVisibility();
        ApplyProtocolVisibility();
        _openingSaved = false;
    }

    /// <summary>The unchecked form fields. A port of 0 means no port.</summary>
    private SavedSession FormAsItStands(string name)
    {
        _ = int.TryParse(PortField.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port);
        return FormSession(name, TargetField.Text, port);
    }

    /// <summary>The unchecked form fields. An empty user is saved empty (PLAN.md 3.2).</summary>
    private SavedSession FormSession(string name, string host, int port) =>
        Settled(new SavedSession
        {
            Name = name,
            Folder = FormFolder.Text,
            Colour = FormColour.SelectedIndex <= 0 ? string.Empty : SessionColours.Names[FormColour.SelectedIndex - 1],
            Host = host,
            Port = port,
            User = UserField.Text,
            AskUser = UserModeCombo.SelectedIndex == 1,
            Auth = (SavedSessionAuth)AuthCombo.SelectedIndex,
            KeyPath = ChosenKey(KeyPathField),
            Terminal = _terminalType,
            Protocol = FormIsRdp ? SessionProtocol.Rdp : SessionProtocol.Ssh,
            Rdp = FormRdpSettings(),
            Startup = StartupCheck.IsChecked == true,
            OwnWindow = OwnWindowCheck.IsChecked == true,
            Font = FormFont(),
            FontSize = FormFontSize(),
            TerminalColours = FormTerminalColours(),
            KeepAlive = FormKeepAlive(),
            Compression = FormCompression(),
            OlderAlgorithms = OlderAlgorithmsCheck.IsChecked == true,
            Environment = EnvironmentField.Text,
            LoginCommands = LoginCommandsField.Text,
            FilesCommand = FilesCommandField.Text,
            Commands = SessionCommandsField.Text,
            Forwards = FormForwardsText,
            Proxy = ProxyField.Text,
            Jump = FormJump(),
            WakeMac = WakeMacField.Text.Trim(),
            WakeWait = FormWakeWait(),
            ForwardAgent = ForwardAgentCheck.IsChecked == true,
            ForwardAllAgentKeys = AgentAllKeysCheck.IsChecked == true,
            X11 = X11Field.Text,
            DelegateKerberos = DelegateKerberosCheck.IsChecked == true,
            Log = LogCheck.IsChecked == true,
        });

    /// <summary>
    /// The session as the form gives it back: only what the form has, without what does not go with the protocol or the
    /// method.
    /// </summary>
    private static SavedSession Settled(SavedSession session)
    {
        bool rdp = session.Protocol == SessionProtocol.Rdp;
        SavedSessionAuth auth = rdp ? SavedSessionAuth.Password : session.Auth;
        string keyPath = auth == SavedSessionAuth.Key && !string.IsNullOrWhiteSpace(session.KeyPath) && session.KeyPath.Trim() != DefaultKey
            ? session.KeyPath.Trim()
            : string.Empty;
        string gateway = session.Jump.Length > 0 ? string.Empty : session.Rdp.Gateway;
        return new SavedSession
        {
            Name = session.Name,
            Folder = session.Folder,
            Colour = SessionColours.IsValid(session.Colour) ? session.Colour : string.Empty,
            Host = session.Host,
            Port = session.Port,
            User = session.User,
            AskUser = session.AskUser,
            Auth = auth,
            KeyPath = keyPath,
            Terminal = rdp ? TerminalTypes.Default : session.Terminal,
            Protocol = rdp ? SessionProtocol.Rdp : SessionProtocol.Ssh,
            Rdp = rdp ? new RdpSettings
            {
                Clipboard = session.Rdp.Clipboard,
                Drives = session.Rdp.Drives,
                Printers = session.Rdp.Printers,
                SmartCards = session.Rdp.SmartCards,
                Audio = session.Rdp.Audio,
                Keys = session.Rdp.Keys,
                LeaveKeys = session.Rdp.LeaveKeys,
                Gateway = gateway,
                GatewayUser = gateway.Length > 0 ? session.Rdp.GatewayUser : string.Empty,
            } : new RdpSettings(),
            Startup = session.Startup,
            OwnWindow = session.OwnWindow,
            Font = rdp || session.Font == DefaultFontItem ? string.Empty : session.Font,
            FontSize = rdp ? 0 : session.FontSize,
            TerminalColours = rdp ? string.Empty : ColorSchemes.Named(session.TerminalColours) is { } scheme ? ColorSchemes.Word(scheme) : session.TerminalColours,
            KeepAlive = rdp ? null : session.KeepAlive,
            Compression = rdp ? null : session.Compression,
            OlderAlgorithms = !rdp && session.OlderAlgorithms,
            Environment = rdp ? string.Empty : session.Environment,
            LoginCommands = rdp ? string.Empty : session.LoginCommands,
            FilesCommand = rdp ? string.Empty : session.FilesCommand,
            Commands = rdp ? string.Empty : session.Commands,
            Forwards = rdp ? string.Empty : CanonicalForwards(session.Forwards),
            Proxy = rdp ? string.Empty : session.Proxy,
            Jump = session.Jump,
            WakeMac = session.WakeMac,
            WakeWait = session.WakeWait,
            ForwardAgent = !rdp && session.ForwardAgent,
            ForwardAllAgentKeys = !rdp && session.ForwardAgent && session.ForwardAllAgentKeys,
            X11 = rdp ? string.Empty : session.X11,
            DelegateKerberos = !rdp && session.DelegateKerberos,
            Log = !rdp && session.Log,
        }.Normalized();
    }

    private RdpSettings FormRdpSettings() => new()
    {
        Clipboard = RdpClipboardCheck.IsChecked == true,
        Drives = RdpDrivesCheck.IsChecked == true,
        Printers = RdpPrintersCheck.IsChecked == true,
        SmartCards = RdpSmartCardsCheck.IsChecked == true,
        Audio = (RdpAudio)Math.Clamp(RdpAudioCombo.SelectedIndex, 0, 2),
        Keys = (RdpKeys)Math.Clamp(RdpKeysCombo.SelectedIndex, 0, 2),
        LeaveKeys = RdpLeaveKeysCheck.IsChecked == true,
        Gateway = FormGateway(),
        GatewayUser = FormGateway().Length > 0 ? GatewayUserField.Text : string.Empty,
    };

    /// <summary>The gateway is empty when there is a jump host (PLAN.md 3.13).</summary>
    private string FormGateway() => FormJump().Length > 0 ? string.Empty : GatewayField.Text.Trim();

    private void JumpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowGatewayRows();

    private void GatewayField_TextChanged(object sender, TextChangedEventArgs e)
    {
        ShowGatewayRows();
        GatewayPasswordRow.Look();
    }

    /// <summary>Shows the gateway box, or why there is none. Its login rows show once a gateway is typed.</summary>
    private void ShowGatewayRows()
    {
        if (GatewayLoginRows is null || GatewayNotUsed is null)
        {
            return; // the form is still being built
        }

        bool jump = FormJump().Length > 0;
        GatewayField.Visibility = jump ? Visibility.Collapsed : Visibility.Visible;
        GatewayNotUsed.Visibility = jump ? Visibility.Visible : Visibility.Collapsed;
        GatewayLoginRows.Visibility = FormGateway().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Empty gives null, the default. Text that is not a number gives -1, which validation refuses.</summary>
    private int? FormKeepAlive() =>
        KeepAliveField.Text.Trim() is not { Length: > 0 } text ? null :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? seconds : -1;

    private bool? FormCompression() => CompressionCombo.SelectedIndex switch { 1 => true, 2 => false, _ => null };

    /// <summary>Empty gives null, the default. Text that is not a number gives -1, which validation refuses.</summary>
    private int? FormWakeWait() =>
        WakeWaitField.Text.Trim() is not { Length: > 0 } text ? null :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? seconds : -1;

    /// <summary>Fills the wake MAC from Windows' ARP table. The host must be awake (PLAN.md 3.14).</summary>
    private void WakeLookupButton_Click(object sender, RoutedEventArgs e) =>
        WatchAction(WakeLookupButton_ClickAsync(sender, e), "the look-up");

    private async Task WakeLookupButton_ClickAsync(object sender, RoutedEventArgs e)
    {
        SplitTargetField();
        string host = TargetField.Text.Trim();
        if (host.Length == 0)
        {
            ShowMessage("wake MAC needs a host to look up", "Bad");
            return;
        }

        string? mac = await Task.Run(() => Wake.MacFromArp(host));
        if (!IsFormShown || TargetField.Text.Trim() != host)
        {
            return; // the form has closed or shows another host now
        }

        if (mac is null)
        {
            ShowMessage("not in the ARP table; connect once while it is awake", "Warn");
            return;
        }

        WakeMacField.Text = mac;
    }

    /// <summary>A selected name that is no saved ssh session is added, so it can be seen.</summary>
    private void ShowJumpChoices(string own, string selected)
    {
        if (!ReferenceEquals(_jumpsOf, _shownSaved) || !string.Equals(_jumpsWithout, own, StringComparison.OrdinalIgnoreCase))
        {
            // The list is not refilled while the sessions file is unchanged.
            (_jumpsOf, _jumpsWithout) = (_shownSaved, own);
            JumpCombo.Items.Clear();
            _ = JumpCombo.Items.Add(_noJump);
            foreach (SavedSession session in _savedSessions.Where(item => item.Protocol == SessionProtocol.Ssh && !string.Equals(item.Name, own, StringComparison.OrdinalIgnoreCase)))
            {
                _ = JumpCombo.Items.Add(session.Name);
            }
        }

        if (selected.Length > 0 && !JumpCombo.Items.Contains(selected))
        {
            _ = JumpCombo.Items.Add(selected);
        }

        JumpCombo.SelectedItem = selected.Length > 0 ? selected : _noJump;
    }

    private string FormJump() => JumpCombo.SelectedItem as string ?? string.Empty;
    private void AdvancedButton_Click(object sender, RoutedEventArgs e) => ShowAdvanced(AdvancedPanel.Visibility != Visibility.Visible);

    private void ShowAdvanced(bool show)
    {
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedButton.Content = show ? "Hide _Advanced" : "Show _Advanced";
    }

    /// <summary>The full font list is filled on first use, not for every new tab.</summary>
    private void FillFonts()
    {
        if (_fontsFilled)
        {
            return;
        }

        _fontsFilled = true;
        object? selected = FontCombo.SelectedItem;
        foreach (string family in MonospaceFonts.All)
        {
            if (!FontCombo.Items.Contains(family))
            {
                FontCombo.Items.Add(family);
            }
        }

        if (selected is not null)
        {
            FontCombo.SelectedItem = selected;
        }
    }

    private void ShowDefaults()
    {
        CompressionDefaultItem.Content = $"default ({(AppSettings.Current.Compression ? "zlib" : "off")})";
        KeepAliveHint.Text = AppSettings.Current.KeepAliveSeconds > 0
            ? $"seconds, empty for {AppSettings.Current.KeepAliveSeconds}"
            : "seconds, empty is off";
    }

    private void FillTerminalColours()
    {
        TerminalColoursCombo.Items.Add(DefaultSchemeChoice());
        foreach (ColorScheme scheme in Enum.GetValues<ColorScheme>())
        {
            TerminalColoursCombo.Items.Add(new SchemeChoice(scheme));
        }

        TerminalColoursCombo.SelectedIndex = 0;
        TerminalColoursCombo.SelectionChanged += (_, _) =>
        {
            if (TerminalColoursCombo.SelectedIndex > 0)
            {
                _unknownTerminalColours = string.Empty;
            }
        };
    }

    private static SchemeChoice DefaultSchemeChoice() =>
        new(AppSettings.Current.ColorScheme, $"default ({ColorSchemes.DisplayName(AppSettings.Current.ColorScheme)})");

    private void ShowTerminalColours(string colours)
    {
        ColorScheme? scheme = ColorSchemes.Named(colours);
        TerminalColoursCombo.SelectedIndex = scheme is { } named ? (int)named + 1 : 0;
        _unknownTerminalColours = scheme is null ? colours : string.Empty;
    }

    private string FormTerminalColours() => TerminalColoursCombo.SelectedIndex > 0
        ? ColorSchemes.Word((ColorScheme)(TerminalColoursCombo.SelectedIndex - 1))
        : _unknownTerminalColours;

    private string FormFont() => FontCombo.SelectedItem is string family && family != DefaultFontItem ? family : string.Empty;

    /// <summary>Empty gives 0, the default size. Text that is not a number gives -1, which validation refuses.</summary>
    private int FormFontSize() =>
        FontSizeField.Text.Trim() is not { Length: > 0 } text ? 0 :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ? size : -1;

    /// <summary>Closes the form after a connect. The tab then goes to its own window if the box says so.</summary>
    private void CloseConnectedForm()
    {
        if (FormStays)
        {
            return;
        }

        bool fromForm = IsFormShown;
        if (IsFormShown)
        {
            TakeForm();
        }

        HideForm();
        if (fromForm)
        {
            RecordChanged?.Invoke(); // until now the record was from before the form
            _ = Dispatcher.BeginInvoke(GoToOwnWindow);
        }
    }

    /// <summary>A Save that waits for passwords to move; the form is locked until it ends (PLAN.md 3.1).</summary>
    private bool _saveWaiting;
    private bool _formLocked;
    private ModalDialog? _lockDialog;
    private IInputElement? _focusBeforeLock;
    private IInputElement? _focusAfterLock;
    private int _lockGeneration;
    private ModalDialog? _pendingFocusDialog;

    private const string MovingPasswords = "moving saved passwords …";

    /// <summary>The line says what the wait is doing, and the form is locked as a connect from it is.</summary>
    private void BeginSaveWait()
    {
        _saveWaiting = true;
        ShowMessage(MovingPasswords, "Dim");
        RefreshFormButtons();
    }

    /// <summary>However the Save ended, the form is unlocked again.</summary>
    private void EndSaveWait()
    {
        _saveWaiting = false;
        RefreshFormButtons();
        if (MessageText.Text == MovingPasswords)
        {
            // Nothing more to say here; a fault's words or the form's next state take the line.
            ShowMessage(string.Empty, "Dim");
        }
    }

    /// <summary>
    /// A connect from the form, or a Save that waits for passwords to move, locks the fields (PLAN.md 3.1). Enter
    /// connects, or saves in the drawer's Edit.
    /// </summary>
    private void RefreshFormButtons()
    {
        bool locked = (IsConnecting && _connectFromForm) || _saveWaiting;
        bool wasLocked = _formLocked;
        if (locked && !wasLocked)
        {
            UnhookPendingFocus();
            _focusBeforeLock = Keyboard.FocusedElement;

            // Only after a Save: a failed connect puts the keyboard in the field it asks for.
            _lockDialog = _saveWaiting ? _dialog : null;
            _focusAfterLock = _focusBeforeLock;
            _lockGeneration++;
        }

        FormPanel.IsEnabled = !locked;
        ConnectButton.IsEnabled = !locked && !IsConnecting;
        SaveSessionButton.IsEnabled = !locked && !_savedReadOnly;
        SaveConnectButton.IsEnabled = !locked && !IsConnecting && !_savedReadOnly;
        SaveSessionButton.IsDefault = _editsSaved;
        ConnectButton.IsDefault = !_editsSaved;

        if (locked && !wasLocked)
        {
            // WPF moves the keyboard off a disabled control at Input priority; remember where it went after that.
            int generation = _lockGeneration;
            ModalDialog? dialog = _dialog;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (_formLocked && generation == _lockGeneration && ReferenceEquals(_dialog, dialog))
                {
                    _focusAfterLock = Keyboard.FocusedElement;
                }
            });
        }
        else if (!locked && wasLocked)
        {
            RestoreFormFocus();
        }

        _formLocked = locked;
    }

    /// <summary>
    /// The keyboard goes back where it was when a Save's wait ends, unless the user moved it meanwhile or the form is
    /// no longer the one that was locked. A restore while the dialog is not active waits until it is active again.
    /// </summary>
    private void RestoreFormFocus()
    {
        ModalDialog? dialog = _lockDialog;
        if (dialog is null || !IsFormShown || !ReferenceEquals(_dialog, dialog))
        {
            ClearFocusRestore();
            return;
        }

        if (!dialog.IsActive)
        {
            if (!ReferenceEquals(_pendingFocusDialog, dialog))
            {
                UnhookPendingFocus();
                _pendingFocusDialog = dialog;
                dialog.Activated += PendingFocus_Activated;
                dialog.Closed += PendingFocus_Closed;
            }

            return;
        }

        ApplyFocusRestore(dialog, clearedByWindow: false);
    }

    private void PendingFocus_Activated(object? sender, EventArgs e)
    {
        if (sender is not ModalDialog dialog || !ReferenceEquals(_pendingFocusDialog, dialog))
        {
            return;
        }

        if (!IsFormShown || !ReferenceEquals(_dialog, dialog))
        {
            ClearFocusRestore();
            return;
        }

        ApplyFocusRestore(dialog, clearedByWindow: true);
    }

    private void PendingFocus_Closed(object? sender, EventArgs e)
    {
        if (sender is ModalDialog dialog && ReferenceEquals(_pendingFocusDialog, dialog))
        {
            ClearFocusRestore();
        }
    }

    private void ApplyFocusRestore(ModalDialog dialog, bool clearedByWindow)
    {
        IInputElement? before = _focusBeforeLock;
        IInputElement? after = _focusAfterLock;
        IInputElement? now = Keyboard.FocusedElement;
        ClearFocusRestore();

        if (before is not UIElement { IsVisible: true, IsEnabled: true } element ||
            !ReferenceEquals(Window.GetWindow(element), dialog))
        {
            return;
        }

        // Inactive windows clear WPF's keyboard focus; that is still nobody at the keyboard having moved it.
        bool stillLeft = ReferenceEquals(now, after) ||
            (clearedByWindow && now is null) ||
            (now is UIElement ancestor && ancestor.IsAncestorOf(element));
        if (!stillLeft)
        {
            return;
        }

        _ = element.Focus();
    }

    private void ClearFocusRestore()
    {
        UnhookPendingFocus();
        _focusBeforeLock = null;
        _focusAfterLock = null;
        _lockDialog = null;
    }

    private void UnhookPendingFocus()
    {
        if (_pendingFocusDialog is { } dialog)
        {
            dialog.Activated -= PendingFocus_Activated;
            dialog.Closed -= PendingFocus_Closed;
            _pendingFocusDialog = null;
        }
    }

    /// <summary>
    /// A connect from the form keeps it open and the window disabled. An RDP page for the jump host would wait for the
    /// form to close and hang, so the form steps aside until it is answered.
    /// </summary>
    internal void StepOwnFormAsideFor(Window owner)
    {
        if (!owner.IsEnabled && _dialog is { IsLoaded: true, IsSuspended: false } dialog &&
            ReferenceEquals(dialog.Owner, owner))
        {
            SuspendDialogForPrompt();
        }
    }

    private void OlderAlgorithms_Changed(object sender, RoutedEventArgs e)
    {
        OlderAlgorithmsNote.Visibility = OlderAlgorithmsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (OlderAlgorithmsCheck.IsKeyboardFocused)
        {
            OlderAlgorithmsNote.BringIntoView(); // ticked by the user, perhaps at the form's lower edge
        }
    }

    private void ForwardAgent_Changed(object sender, RoutedEventArgs e) => UpdateAgentForwardingState();

    private void ProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProtocolCombo is null || PortField is null || AuthCombo is null)
        {
            return;
        }

        bool rdp = FormIsRdp;
        string rdpPort = SavedSession.DefaultRdpPort.ToString(CultureInfo.InvariantCulture);
        if (rdp && PortField.Text.Trim() == "22")
        {
            PortField.Text = rdpPort;
        }
        else if (!rdp && PortField.Text.Trim() == rdpPort)
        {
            PortField.Text = "22";
        }

        if (rdp)
        {
            // RDP has only password login, so the password row must be shown.
            _sshMethod = _openingSaved ? null : AuthCombo.SelectedIndex;
            AuthCombo.SelectedIndex = (int)SavedSessionAuth.Password;
            ShowAdvanced(true);
        }
        else if (!_openingSaved && _sshMethod is { } method)
        {
            AuthCombo.SelectedIndex = method;
        }

        ApplyProtocolVisibility();
    }

    /// <summary>The user field's tooltip for an SSH session (PLAN.md 3.2).</summary>
    public const string SshUserHint = "the user on the server: user or DOMAIN\\user; empty: as \"if empty\" says";

    /// <summary>The user field's tooltip for an RDP session (PLAN.md 3.2, 3.13).</summary>
    public const string RdpUserHint = "user, DOMAIN\\user or user@domain; empty: asked when connecting";

    /// <summary>PLAN.md 3.13.</summary>
    private void ApplyProtocolVisibility()
    {
        if (RdpPanel is null || AuthRow is null || TerminalRow is null || FontRow is null || SshOnlyAdvancedPanel is null || LogCheck is null || TerminalSection is null || SshOnlyNetworkRows is null)
        {
            return;
        }

        bool rdp = FormIsRdp;
        UserField.ToolTip = rdp ? RdpUserHint : SshUserHint;
        RdpPanel.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
        AuthRow.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        TerminalSection.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        TerminalRow.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        FontRow.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        LogCheck.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        SshOnlyAdvancedPanel.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        SshOnlyNetworkRows.Visibility = rdp ? Visibility.Collapsed : Visibility.Visible;
        GatewayRows.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
        ApplyAuthVisibility();
        UpdateHostKeyState();
    }
}
