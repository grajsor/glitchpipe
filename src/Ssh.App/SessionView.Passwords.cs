using System.ComponentModel;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ssh.App;

// Saved and typed passwords: the form's rows for them, the offer to save one, and which saved one a login may use.
public partial class SessionView
{
    /// <summary>A password is saved for the form's password session, and the form shows another method.</summary>
    private bool _leavesPassword;

    /// <summary>The target whose saved password made the app tick <c>save password</c>; empty when it did not.</summary>
    private string _tickedTarget = string.Empty;

    /// <summary>One login of one connect, the tab's own or that of <paramref name="hop"/>, and its saved password.</summary>
    private sealed class SavedLogin(string target, JumpHost? hop = null)
    {
        public string Target { get; } = target;

        public JumpHost? Hop { get; } = hop;

        /// <summary>The lines above a question for this login's password (<see cref="LoginPrompt.Ask"/>).</summary>
        public string Lines { get; init; } = string.Empty;

        /// <summary>The saved password was the last one sent: nobody was asked for one since.</summary>
        public volatile bool Sent;

        /// <summary>The server asked for something more: what it refuses then is not the password alone.</summary>
        public volatile bool StepAsked;
    }

    /// <summary>
    /// The target whose saved password this tab may use: only a linked
    /// password session's, while the form still has that session's target.
    /// </summary>
    private string? SavedPasswordTarget()
    {
        if (_linkedSession is not { Auth: SavedSessionAuth.Password, Name.Length: > 0 } linked ||
            !TryFormTarget(out string target, out _, split: false))
        {
            return null;
        }

        if (linked.Protocol == SessionProtocol.Rdp)
        {
            return SavedRdpPasswordTarget(FormAsItStands(linked.Name));
        }

        return string.Equals(target, linked.Target, StringComparison.OrdinalIgnoreCase) ? linked.Target : null;
    }

    /// <summary>
    /// The credential target whose saved password this tab may use for an RDP
    /// connect: only the linked password session's, and only while
    /// <paramref name="session"/>, the form, still has that session's user
    /// (domain included), host and port, through the same jump host.
    /// </summary>
    private string? SavedRdpPasswordTarget(SavedSession session)
    {
        if (_linkedSession is not { Protocol: SessionProtocol.Rdp, Auth: SavedSessionAuth.Password, Name.Length: > 0 } linked)
        {
            return null;
        }

        string target = CredentialTargetOf(linked);
        return string.Equals(CredentialTargetOf(session), target, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    /// <summary>The user <see cref="SavedRdpPasswordTarget"/> is for at this address, whoever logs in; null when it has none.</summary>
    private string? SavedRdpPasswordUser(SavedSession session) =>
        _linkedSession is { User.Length: > 0 } linked && SavedRdpPasswordTarget(session with { User = linked.User }) is not null ? linked.User : null;

    private string CredentialTargetOf(SavedSession session) => SavedPasswords.CredentialTargetOf(session, _savedSessions);

    /// <summary>
    /// Whether the linked remote desktop, as its file has it now, still looks for its password under this name. A file
    /// that cannot be read just now says nothing against it.
    /// </summary>
    private bool IsStillSavedAs(string target)
    {
        SavedSessionLoadResult now = _savedStore.Read();
        return target.Length > 0 && (now.Error is not null ||
            (now.Sessions.FirstOrDefault(item => string.Equals(item.Name, _linkedSession?.Name, StringComparison.OrdinalIgnoreCase))
                is { Protocol: SessionProtocol.Rdp, Auth: SavedSessionAuth.Password } saved &&
            string.Equals(SavedPasswords.CredentialTargetOf(saved, now.Sessions), target, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The password half of Save: ticked with a typed password saves it; a tick
    /// the app set for a saved password and the user took away forgets it; else
    /// it stays, and a changed target takes it along unless the new target has
    /// one of its own.
    /// </summary>
    private void SaveFormPassword(SavedSession? original, SavedSession session, IReadOnlyList<SavedSession> before, List<SavedSession> sessions)
    {
        // The others first: this session may be their jump host. One of them refused does not keep this one's back.
        Win32Exception? refused = null;
        try
        {
            SavedPasswords.FollowJumpHosts(before, sessions, except: session.Name);
        }
        catch (Win32Exception ex)
        {
            refused = ex;
        }

        // A typed proxy password is kept with the session's proxy; one no
        // saved session uses any more is forgotten.
        if (session.ParsedProxy is { User.Length: > 0 } proxy && ProxyPasswordField.Password.Length > 0)
        {
            SavedPasswords.Write(proxy.CredentialTarget, ProxyPasswordField.Password);
        }

        // A gateway's likewise.
        if (session.GatewayCredentialTarget is { Length: > 0 } gateway && GatewayPasswordField.Password.Length > 0)
        {
            SavedPasswords.Write(gateway, GatewayPasswordField.Password);
        }

        if (original is not null)
        {
            SavedPasswords.ForgetUnusedProxy(original, sessions);
        }

        string typed = PasswordField.Password;
        bool save = SavePasswordCheck.IsChecked == true;
        string target = SavedPasswords.CredentialTargetOf(session, sessions);

        // The target whose password was this session's; a session with another method has none, only an address.
        string leftTarget = original is null ? string.Empty : SavedPasswords.CredentialTargetOf(original, before);
        string originalTarget = original is { Auth: SavedSessionAuth.Password } ? leftTarget : string.Empty;
        string filledTarget = SavedPasswords.CredentialTargetOf(_formFilled, before);
        if (session.Auth == SavedSessionAuth.Password)
        {
            if (save && typed.Length > 0)
            {
                SavedPasswords.Write(target, typed);
            }
            else if (!save && _tickedTarget.Length > 0)
            {
                SavedPasswords.Delete(_tickedTarget);
                if (Same(target, originalTarget))
                {
                    // Another tab may have moved the session, and its password, meanwhile.
                    SavedPasswords.Delete(target);
                }
            }
            else if (originalTarget.Length > 0 && !string.Equals(originalTarget, target, StringComparison.Ordinal) &&
                     // Capitals alone: the same one, by its new name, unless another session logs in by the old one.
                     (Same(originalTarget, target)
                         ? !sessions.Any(other => string.Equals(SavedPasswords.CredentialTargetOf(other, sessions), originalTarget, StringComparison.Ordinal))
                         : !SavedPasswords.Exists(target)) &&
                     SavedPasswords.Read(originalTarget) is { } kept)
            {
                SavedPasswords.Write(target, kept);
            }
        }

        // Back at the target the form was filled with, from one it never showed:
        // the password saved there meanwhile is not this Save's to forget.
        bool wentBack = Same(target, filledTarget) && !Same(leftTarget, filledTarget);

        // Capitals alone move a session that finds its password by its login (ME is not me there), not one that has its own.
        bool moved = original is not null && !(original.Auth == SavedSessionAuth.Password || session.Auth == SavedSessionAuth.Password
            ? Same(leftTarget, target)
            : string.Equals(leftTarget, target, StringComparison.Ordinal));
        if (original is not null && moved && !wentBack)
        {
            SavedPasswords.ForgetLeft(original, before, sessions);
        }
        else if (originalTarget.Length > 0 && session.Auth != SavedSessionAuth.Password)
        {
            SavedPasswords.ForgetUnused(originalTarget, sessions);
        }

        if (refused is not null)
        {
            throw refused;
        }

        static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A login's saved password as its server gets it (PLAN.md 2.4): once, and not when this tab asks for it since
    /// one was refused. <paramref name="taken"/> runs when it is sent. The request's questions must be set already. The
    /// terminal says a refusal, unless the request has another place for it.
    /// </summary>
    private void KeepSavedPasswordRules(SavedLogin login, AuthRequest auth, Action? taken = null)
    {
        if (auth.SavedPassword is { } read)
        {
            auth.SavedPassword = () =>
            {
                if (login.Sent || (_refusedSaved.TryGetValue(login.Target, out int writes) && writes == SavedPasswords.Writes) ||
                    read() is not { } stored)
                {
                    return null;
                }

                login.Sent = true;
                taken?.Invoke();
                return stored;
            };
        }

        auth.AskKeyboardPrompt = Noted(auth.AskKeyboardPrompt);
        auth.AskEchoedPrompt = Noted(auth.AskEchoedPrompt);
        auth.TryRefused ??= _ => _login.Say(SavedPasswordRefused(login) ? "the server refused the saved password\r\n" : "Access denied\r\n", login.Lines);

        auth.AskPassword = Typed(auth.AskPassword);
        auth.AskPasswordPrompt = Typed(auth.AskPasswordPrompt);

        Func<string, string?>? Noted(Func<string, string?>? ask) => ask is null ? null : text =>
        {
            login.StepAsked = true;
            return ask(text);
        };

        Func<T, string?>? Typed<T>(Func<T, string?>? ask) => ask is null ? null : asked =>
        {
            login.Sent = false;
            return ask(asked);
        };
    }

    /// <summary>
    /// The server refused what it had and asks once more: a saved password this tab sends no more by itself.
    /// True when that is what was refused; with a code beside it either may have been the wrong one.
    /// </summary>
    private bool SavedPasswordRefused(SavedLogin login)
    {
        if (!login.Sent)
        {
            return false;
        }

        login.Sent = false;
        _refusedSaved[login.Target] = SavedPasswords.Writes;
        return !login.StepAsked;
    }

    /// <summary>
    /// A connect is over; <paramref name="logins"/> are in the order they were made. The login that
    /// <paramref name="ex"/> says failed is returned when its saved password was the last thing its server got: the
    /// next connect asks, or it would be sent for good. A line that is only lost may be the network's doing, once;
    /// after a refused key too, and the second time <paramref name="ex"/> is not retried.
    /// The logins before it went through, and with no failure all did.
    /// </summary>
    private SavedLogin? JudgeSavedPasswords(IReadOnlyList<SavedLogin> logins, SshConnectException? ex)
    {
        foreach (SavedLogin login in logins)
        {
            bool lostBefore = _lostAtLogin.Remove(login.Target);
            if (ex is null || !ReferenceEquals(login.Hop, ex.Hop))
            {
                if (login.Sent)
                {
                    _ = _refusedSaved.TryRemove(login.Target, out _);
                }

                continue;
            }

            if (ex.CutAfterKey)
            {
                ex.Retryable &= !lostBefore;
                _ = _lostAtLogin.Add(login.Target);
                return null;
            }

            if (!login.Sent || ex is not { LoginFailed: true, Cancelled: false, PasswordNotRefused: false })
            {
                return null;
            }

            if (!ex.Retryable || lostBefore)
            {
                _refusedSaved[login.Target] = SavedPasswords.Writes;
            }

            _ = _lostAtLogin.Add(login.Target);
            return login;
        }

        return null;
    }

    /// <summary>
    /// A password typed in the terminal, for a session with a user, is
    /// offered for Credential Manager on the status line. Never a passphrase,
    /// a proxy password, a saved one or a form one.
    /// </summary>
    private void ShowSaveOfferIfNeeded(Session session, bool passwordAsked)
    {
        if (!passwordAsked || session.PasswordUsed is null || session.User.Length == 0)
        {
            return;
        }

        string password = session.PasswordUsed.Reveal();
        if (password.Length == 0)
        {
            return;
        }

        string target = SavedSession.TargetOf(session.User, session.Host, session.Port);
        if (session.User.Contains(':') || AppSettings.Current.NeverOffers(target))
        {
            return;
        }

        _saveOfferTarget = target;
        _saveOfferPassword?.Dispose();
        _saveOfferPassword = new ProtectedSecret(password);
        SaveOfferText.Text = $"save the password for {session.User}@{session.Host}?";
        ProgressNotice.TipWhenCut(SaveOfferText);
        SaveOffer.Visibility = Visibility.Visible;
        Live.Announce(SaveOfferText);
        StatusLinks.Visibility = Visibility.Collapsed;
    }

    /// <summary>In a narrow tab the offer's text gives way, at most 320 px of it, so its buttons stay in the bar.</summary>
    private void SaveOffer_Room(object sender, SizeChangedEventArgs e)
    {
        double rest = SaveOffer.DesiredSize.Width - SaveOfferText.DesiredSize.Width + StatusLatency.DesiredSize.Width;
        // The bar itself grows with what does not fit in it; the tab does not.
        double room = Surface.ActualWidth - StatusBar.Margin.Left - StatusBar.Margin.Right;
        SaveOfferText.MaxWidth = Math.Clamp(room - rest, 0, 320);
    }

    private void HideSaveOffer()
    {
        _saveOfferTarget = null;
        _saveOfferPassword?.Dispose();
        _saveOfferPassword = null;
        SaveOffer.Visibility = Visibility.Collapsed;
        Live.Announce(SaveOfferText, routine: true); // the next offer may have the same words
    }

    private void SaveOfferSave_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_saveOfferTarget is { Length: > 0 } target && _saveOfferPassword is { } secret)
            {
                SavedPasswords.Write(target, secret.Reveal());
                _typedSecret = _typedOnceSaved;
            }
        }
        catch (Win32Exception ex)
        {
            ShowMessage($"the password could not be saved: {ex.Message}", "Bad");
            return;
        }

        HideSaveOffer();
        FocusTerminal();
    }

    /// <summary>The offer stands and can be answered: not while its Never is being written.</summary>
    internal bool OffersToSavePassword => SaveOffer is { Visibility: Visibility.Visible, IsEnabled: true };

    internal void SavePasswordFromMenu()
    {
        if (OffersToSavePassword) // it may have gone while the menu was open
        {
            SaveOfferSave_Click(SaveOfferSave, new RoutedEventArgs());
        }
    }

    private void SaveOfferNotNow_Click(object sender, RoutedEventArgs e)
    {
        HideSaveOffer();
        FocusTerminal();
    }

    private async void SaveOfferNever_Click(object sender, RoutedEventArgs e)
    {
        string? target = _saveOfferTarget is { Length: > 0 } offered ? offered : null;
        if (target is null)
        {
            HideSaveOffer();
            FocusTerminal();
            return;
        }

        // The offer's Never is one click, not a settings page: its write goes
        // to the pool instead of holding the window on the file's lock (vetting
        // J-7), and it changes the settings in force at the write, not at the
        // click, so another tab's Never or a Settings Apply is kept (vetting R126-4).
        // The offer stays, its buttons off, until the write is done: a failed
        // write stored nothing, so the offer is still there to answer (nightly 520).
        SaveOffer.IsEnabled = false;
        try
        {
            await Task.Run(() => AppSettings.Update(settings => settings.WithNeverOffer(target, true), out _)).ConfigureAwait(true);
            if (!IsClosed && _saveOfferTarget == target)
            {
                HideSaveOffer();
                FocusTerminal();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!IsClosed)
            {
                ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
            }
        }
        finally
        {
            if (!IsClosed)
            {
                SaveOffer.IsEnabled = true;
            }
        }
    }

    private void EnterPassphraseMode()
    {
        _passphraseMode = true;
        _passphraseChoice = ChosenKey(KeyPathField);
        PasswordField.Clear();
        ApplyAuthVisibility();
        AskIn(PasswordField);
    }

    private void LeavePassphraseMode()
    {
        _passphraseMode = false;
        PasswordField.Clear();
        ApplyAuthVisibility();
    }

    /// <summary>
    /// One place decides which of the key-path and password controls is in the
    /// field: key, password, or the in-place passphrase for an encrypted key.
    /// </summary>
    private void ApplyAuthVisibility()
    {
        if (PasswordRow is null || KeyRow is null || AuthCombo is null)
        {
            return;
        }

        bool password = AuthCombo.SelectedIndex == (int)SavedSessionAuth.Password;
        bool key = AuthCombo.SelectedIndex == (int)SavedSessionAuth.Key;
        Visibility passwordRow = password || _passphraseMode ? Visibility.Visible : Visibility.Collapsed;
        PasswordLabel.Text = _passphraseMode ? "passphrase" : "password";
        AutomationProperties.SetName(PasswordField, _passphraseMode ? "Passphrase" : "Password");
        PasswordLabel.Visibility = passwordRow;
        PasswordRow.Visibility = passwordRow;
        Visibility saveBox = password && !_passphraseMode ? Visibility.Visible : Visibility.Collapsed;
        SavePasswordCheck.Visibility = saveBox;
        PasswordStateRow.Visibility =
            !_passphraseMode &&
            (PasswordState.Text.Length > 0 || ForgetPasswordButton.Visibility == Visibility.Visible ||
             AskAgainButton.Visibility == Visibility.Visible)
                ? Visibility.Visible
                : Visibility.Collapsed;
        KeyLabel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        KeyRow.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The password state under the row for a named session:
    /// <c>saved · leave empty to use it</c> with Forget, or
    /// <c>never offered</c> with Ask Again. Never is independent of the auth
    /// method, so a mark made by a key session's password fallback still has
    /// its undo. Both buttons show when a password is saved and the target is
    /// also marked never. An ssh session with another method says so when a
    /// password is saved that its login would go on to (PLAN.md 2.4).
    /// </summary>
    private void UpdatePasswordState(SavedSession session, bool resetSaveChoice = true)
    {
        bool named = session.Name.Length > 0;
        _passwordStateTarget = CredentialTargetOf(_passwordStateOf);
        bool saved = named && session.Auth == SavedSessionAuth.Password &&
            SavedPasswords.Exists(_passwordStateTarget);
        bool fallback = named && session is { Protocol: SessionProtocol.Ssh, Auth: not SavedSessionAuth.Password } &&
            _passwordStateOf.EffectiveUser is { Length: > 0 } user &&
            SavedPasswords.ReadForLogin(user, _passwordStateOf.Host, _passwordStateOf.Port) is not null;
        bool never = named && AppSettings.Current.NeverOffers(_passwordStateTarget);
        if (resetSaveChoice)
        {
            SavePasswordCheck.IsChecked = saved;
            _tickedTarget = saved ? _passwordStateTarget : string.Empty;
        }

        PasswordState.Text = saved ? "saved · leave empty to use it"
            : fallback ? "a password is saved for this address"
            : never ? "never offered" : string.Empty;
        ForgetPasswordButton.Visibility = saved || fallback ? Visibility.Visible : Visibility.Collapsed;
        AskAgainButton.Visibility = never ? Visibility.Visible : Visibility.Collapsed;
        _leavesPassword = saved && AuthCombo.SelectedIndex != (int)SavedSessionAuth.Password;
        if (_leavesPassword)
        {
            ShowLeftPassword(session);
        }
    }

    /// <summary>
    /// The state of a password session that the form shows with another method: what Save would do with its saved
    /// password. Nothing once the address is another one too: whether it goes then depends on more (<see cref="SavedPasswords.ForgetLeft"/>).
    /// </summary>
    private void ShowLeftPassword(SavedSession session)
    {
        SavedSession after = SessionMerge.Merge(session, _formFilled, FormAsItStands(session.Name));
        bool here = IsItsAddress(session) && IsItsAddress(after); // the form a cancelled edit put back may have another than its session
        PasswordState.Text = !here ? string.Empty
            : SavedPasswords.IsUsed(_passwordStateTarget, [.. _savedSessions.Select(item =>
                string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase) ? after : item)])
                ? "a password is saved for this address"
                : "the saved password is forgotten on Save";
        ForgetPasswordButton.Visibility = here ? Visibility.Visible : Visibility.Collapsed;

        bool IsItsAddress(SavedSession one) => string.Equals(CredentialTargetOf(one), _passwordStateTarget, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>At every key typed there, so without a look in Credential Manager.</summary>
    private void AddressChanged()
    {
        if (_leavesPassword && !_openingSaved && _linkedSession is { } session)
        {
            ShowLeftPassword(session);
            ApplyAuthVisibility();
        }
    }

    private void ForgetPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_passwordStateTarget.Length > 0)
        {
            try
            {
                SavedPasswords.Delete(_passwordStateTarget);
            }
            catch (Win32Exception ex)
            {
                ShowMessage($"the saved password could not be forgotten: {ex.Message}", "Bad");
                return;
            }
        }

        SavePasswordCheck.IsChecked = false;
        UpdatePasswordState(_linkedSession ?? new SavedSession());
    }

    /// <summary>The Credential Manager name of the password of the proxy in the form; null when it has no user.</summary>
    private string? FormProxyTarget() =>
        ProxySetting.TryParse(ProxyField.Text, out ProxySetting? proxy, out _) && proxy is { User.Length: > 0 } ? proxy.CredentialTarget : null;

    /// <summary>The same for the gateway in the form (PLAN.md 3.13).</summary>
    private string? FormGatewayTarget() =>
        new SavedSession { Rdp = new RdpSettings { Gateway = FormGateway(), GatewayUser = GatewayUserField.Text.Trim() } }.GatewayCredentialTarget is { Length: > 0 } target ? target : null;

    private WayPassword ProxyPasswordRow =>
        field ??= new WayPassword(ProxyPasswordField, ProxyPasswordHint, ForgetProxyPasswordButton, FormProxyTarget);

    private WayPassword GatewayPasswordRow =>
        field ??= new WayPassword(GatewayPasswordField, GatewayPasswordHint, ForgetGatewayPasswordButton, FormGatewayTarget);

    private void ProxyField_TextChanged(object sender, TextChangedEventArgs e) => ProxyPasswordRow.Look();
    private void ProxyPasswordField_PasswordChanged(object sender, RoutedEventArgs e) => ProxyPasswordRow.Show();
    private void ForgetProxyPasswordButton_Click(object sender, RoutedEventArgs e) => ForgetWayPassword(ProxyPasswordRow);
    private void GatewayPasswordField_PasswordChanged(object sender, RoutedEventArgs e) => GatewayPasswordRow.Show();
    private void ForgetGatewayPasswordButton_Click(object sender, RoutedEventArgs e) => ForgetWayPassword(GatewayPasswordRow);

    private void ForgetWayPassword(WayPassword row)
    {
        try
        {
            row.Forget();
        }
        catch (Win32Exception ex)
        {
            ShowMessage($"the saved password could not be forgotten: {ex.Message}", "Bad");
        }
    }

    /// <summary>
    /// The password row of a proxy or a gateway: whether one is saved for what stands in the form (PLAN.md 3.8). Asked
    /// beside the window's thread, since it is asked at every key typed there; only the last answer counts.
    /// </summary>
    private sealed class WayPassword(PasswordBox box, TextBlock hint, Button forget, Func<string?> target)
    {
        private bool _saved;
        private int _look;

        public async void Look()
        {
            int look = ++_look;
            _saved = false; // what was found was for another one, or from before
            Show();
            if (target() is not { } name)
            {
                return;
            }

            bool saved = await Task.Run(() => SavedPasswords.Exists(name));
            if (look == _look)
            {
                _saved = saved;
                Show();
            }
        }

        /// <summary>The words in the empty box, for a screen reader the box's help, and Forget.</summary>
        public void Show()
        {
            using SecureString typed = box.SecurePassword; // not Password: only its length is asked
            bool shown = _saved && typed.Length == 0;
            hint.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(box, shown ? hint.Text : string.Empty); // empty: its tooltip
            forget.Visibility = _saved ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Forget()
        {
            if (target() is { } name)
            {
                SavedPasswords.Delete(name);
            }

            Look();
        }
    }

    private void AskAgainButton_Click(object sender, RoutedEventArgs e)
    {
        if (_passwordStateTarget.Length > 0)
        {
            try
            {
                string target = _passwordStateTarget;
                AppSettings.Update(settings => settings.WithNeverOffer(target, false), out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowMessage($"settings could not be saved: {ex.Message}", "Bad");
                return;
            }
        }

        UpdatePasswordState(_linkedSession ?? new SavedSession(), resetSaveChoice: false);
    }

    private void AuthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyPathField is null || PasswordField is null || MessageText is null || _openingSaved)
        {
            ApplyAuthVisibility();
            return;
        }

        _passphraseMode = false;
        PasswordField.Clear();
        ApplyAuthVisibility();
        ShowMessage(string.Empty, "Dim");
    }
}
