using System.ComponentModel;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Ssh.App;

public partial class SessionView
{
    /// <summary>A password is saved for the form's password session, but the form shows another method.</summary>
    private bool _leavesPassword;

    /// <summary>The target whose saved password made the app tick <c>save password</c>. It is empty when the app did not.</summary>
    private string _tickedTarget = string.Empty;

    /// <summary>One login of one connect and its saved password: the tab's own login, or that of <paramref name="hop"/>.</summary>
    private sealed class SavedLogin(string target, JumpHost? hop = null)
    {
        public string Target { get; } = target;

        public JumpHost? Hop { get; } = hop;

        /// <summary>The lines printed above this login's password question (<see cref="LoginPrompt.Ask"/>).</summary>
        public string Lines { get; init; } = string.Empty;

        /// <summary>The saved password was sent last, and nobody has been asked for one since.</summary>
        public volatile bool Sent;

        /// <summary>The server asked for something more, so a later refusal may not be about the password.</summary>
        public volatile bool StepAsked;
    }

    /// <summary>Only a linked password session has one, and only while <paramref name="wanted"/> still has that session's target.</summary>
    private string? SavedPasswordTarget(SavedSession wanted)
    {
        if (_linkedSession is not { Auth: SavedSessionAuth.Password, Name.Length: > 0 } linked ||
            !TryTarget(wanted, out string target, out _))
        {
            return null;
        }

        if (linked.Protocol == SessionProtocol.Rdp)
        {
            return SavedRdpPasswordTarget(wanted with { Name = linked.Name });
        }

        return string.Equals(target, linked.Target, StringComparison.OrdinalIgnoreCase) ? linked.Target : null;
    }

    /// <summary>
    /// The saved password an RDP connect may use: only the linked password session's. <paramref name="session"/>, the
    /// form, must still have its user (with domain), host, port and jump host.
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

    /// <summary>
    /// The user whose password <see cref="SavedRdpPasswordTarget"/> names at this address, whoever logs in. Null when
    /// there is none.
    /// </summary>
    private string? SavedRdpPasswordUser(SavedSession session) =>
        _linkedSession is { User.Length: > 0 } linked && SavedRdpPasswordTarget(session with { User = linked.User }) is not null ? linked.User : null;

    private string CredentialTargetOf(SavedSession session) => SavedPasswords.CredentialTargetOf(session, _savedSessions);

    /// <summary>
    /// Whether the linked remote desktop, as saved on disk now, still uses this password name. A file that cannot be
    /// read now does not count against it.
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
    /// A ticked, typed password is saved. A saved one is forgotten if the user unticks a box the app had ticked. Else
    /// it stays, and moves to a changed target that has none.
    /// </summary>
    private void SaveFormPassword(SavedSession? original, SavedSession session, IReadOnlyList<SavedSession> before, List<SavedSession> sessions)
    {
        // The others go first, as this session may be their jump host. If one of them is refused, this one is still
        // saved.
        Win32Exception? refused = null;
        try
        {
            SavedPasswords.FollowJumpHosts(before, sessions, except: session.Name);
        }
        catch (Win32Exception ex)
        {
            refused = ex;
        }

        // A typed proxy password is saved with the session's proxy. One that no saved session uses is forgotten.
        if (session.ParsedProxy is { User.Length: > 0 } proxy && ProxyPasswordField.Password.Length > 0)
        {
            SavedPasswords.Write(proxy.CredentialTarget, ProxyPasswordField.Password);
        }

        // The same for a gateway's password.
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

        // The session's old password target. With another login method it is only an address and has no password.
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
                    // Another tab may have moved the session and its password in the meantime.
                    SavedPasswords.Delete(target);
                }
            }
            else if (originalTarget.Length > 0 && !string.Equals(originalTarget, target, StringComparison.Ordinal) &&
                     // Only capitals changed: the password moves to the new name, unless another session logs in with
                     // the old one.
                     (Same(originalTarget, target)
                         ? !sessions.Any(other => string.Equals(SavedPasswords.CredentialTargetOf(other, sessions), originalTarget, StringComparison.Ordinal))
                         : !SavedPasswords.Exists(target)) &&
                     SavedPasswords.Read(originalTarget) is { } kept)
            {
                SavedPasswords.Write(target, kept);
            }
        }

        // The form is back at its original target after showing another. A password saved at the original meanwhile
        // must not be forgotten.
        bool wentBack = Same(target, filledTarget) && !Same(leftTarget, filledTarget);

        // A change of capitals moves a password that is found by login, as ME is not me there. It does not move a
        // session's own password.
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
    /// The saved password is sent once, and not after a refusal (PLAN.md 2.4). <paramref name="taken"/> runs when it is
    /// sent. Set the request's questions first. The terminal reports a refusal, unless the request has another place
    /// for it.
    /// </summary>
    private void KeepSavedPasswordRules(SavedLogin login, AuthRequest auth, Action? taken = null)
    {
        if (auth.SavedPassword is { } read)
        {
            auth.SavedPassword = () =>
                login.Sent || (_refusedSaved.TryGetValue(login.Target, out int writes) && writes == SavedPasswords.Writes) ? null : read();
            auth.SavedPasswordSent = () =>
            {
                login.Sent = true;
                taken?.Invoke();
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
    /// The server refused and asks again, so this tab no longer sends the saved password by itself. Returns true if the
    /// password was what was refused. With a code beside it, either one may have been wrong.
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
    /// The <paramref name="logins"/> are in the order made. The logins before the failed one went through, and with no
    /// failure all did. Returns the failed one if its saved password was the last thing sent: the next connect asks, or
    /// that password would be sent for good. One lost connection may be the network's fault, also after a refused key,
    /// and the second time <paramref name="ex"/> is not retried.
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
    /// Offers to save a password that was typed in the terminal, for a session with a user. It never offers a
    /// passphrase, a proxy password, a saved password or one from the form.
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

    /// <summary>In a narrow tab the offer's text shrinks, to at most 320 px, so its buttons stay in the bar.</summary>
    private void SaveOffer_Room(object sender, SizeChangedEventArgs e)
    {
        double rest = SaveOffer.DesiredSize.Width - SaveOfferText.DesiredSize.Width + StatusLatency.DesiredSize.Width;
        // The bar grows when something does not fit in it, but the tab does not.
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

    /// <summary>False while its Never is being written.</summary>
    internal bool OffersToSavePassword => SaveOffer is { Visibility: Visibility.Visible, IsEnabled: true };

    internal void SavePasswordFromMenu()
    {
        if (OffersToSavePassword) // it may be gone since the menu opened
        {
            SaveOfferSave_Click(SaveOfferSave, new RoutedEventArgs());
        }
    }

    private void SaveOfferNotNow_Click(object sender, RoutedEventArgs e)
    {
        HideSaveOffer();
        FocusTerminal();
    }

    private void SaveOfferNever_Click(object sender, RoutedEventArgs e) =>
        WatchAction(SaveOfferNever_ClickAsync(sender, e), "saving the answer");

    private async Task SaveOfferNever_ClickAsync(object sender, RoutedEventArgs e)
    {
        string? target = _saveOfferTarget is { Length: > 0 } offered ? offered : null;
        if (target is null)
        {
            HideSaveOffer();
            FocusTerminal();
            return;
        }

        // Never is one click, so the write runs on the pool and the UI thread does not wait for the file's lock. It
        // changes the settings as they are at the write, so another tab's Never or a Settings Apply is kept. The offer
        // stays, with its buttons off, until the write is done. If the write fails, the user can still answer.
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

    /// <summary>The one place that decides whether the field shows a key, a password or the passphrase of an encrypted key.</summary>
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
    /// Shows saved (Forget) or never offered (Ask Again), and both can show. A key session can get the never mark from
    /// its password fallback, so it can be undone for any method. A saved password that such a session would use is
    /// shown too (PLAN.md 2.4).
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
    /// What Save would do with the password when the form shows another method. Nothing if the address changed too
    /// (<see cref="SavedPasswords.ForgetLeft"/>).
    /// </summary>
    private void ShowLeftPassword(SavedSession session)
    {
        SavedSession after = SessionMerge.Merge(session, _formFilled, FormAsItStands(session.Name));
        bool here = IsItsAddress(session) && IsItsAddress(after); // after a cancelled edit the form may have another address than its session
        PasswordState.Text = !here ? string.Empty
            : SavedPasswords.IsUsed(_passwordStateTarget, [.. _savedSessions.Select(item =>
                string.Equals(item.Name, session.Name, StringComparison.OrdinalIgnoreCase) ? after : item)])
                ? "a password is saved for this address"
                : "the saved password is forgotten on Save";
        ForgetPasswordButton.Visibility = here ? Visibility.Visible : Visibility.Collapsed;

        bool IsItsAddress(SavedSession one) => string.Equals(CredentialTargetOf(one), _passwordStateTarget, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs at every key typed, so it does not look in Credential Manager.</summary>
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

    /// <summary>The Credential Manager name of the proxy's password. Null when the proxy has no user.</summary>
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
    /// The password row of a proxy or gateway: whether one is saved for what the form holds (PLAN.md 3.8). The look-up
    /// runs off the UI thread at every key typed, and only the last answer counts.
    /// </summary>
    private sealed class WayPassword(PasswordBox box, TextBlock hint, Button forget, Func<string?> target)
    {
        private bool _saved;
        private int _look;

        public void Look() =>
            Faults.Quiet(LookAsync(), "the look for a saved password");

        private async Task LookAsync()
        {
            int look = ++_look;
            _saved = false; // what was found before no longer applies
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

        /// <summary>Shows the hint in the empty box, the same as the box's help for a screen reader, and Forget.</summary>
        public void Show()
        {
            using SecureString typed = box.SecurePassword; // only the length is read, so not Password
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
