using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

public partial class SessionView
{
    private IReadOnlyList<int> _retryDelays = ReconnectSchedule.DefaultDelays;
    private TimeSpan _retryGiveUp = TimeSpan.FromMinutes(ReconnectSchedule.DefaultGiveUpMinutes);

    // The retry schedule comes from Settings (PLAN.md 3.7). For tests, SSH_RECONNECT_INTERVAL and SSH_RECONNECT_GIVEUP
    // (seconds) replace every delay and the give-up time.
    private static readonly TimeSpan? RetryInterval = SecondsFromEnvironment("SSH_RECONNECT_INTERVAL");

    private static readonly TimeSpan? RetryGiveUp = SecondsFromEnvironment("SSH_RECONNECT_GIVEUP");

    /// <summary>The tab no longer retries by itself, and its form is closed.</summary>
    internal bool IsEnded => _life.Phase == TabPhase.Ended && !IsFormShown;

    /// <summary>A failure outside the dialog ends the tab, with the reason on the status line and the two ways on.</summary>
    private void EndWithoutDialog(string? message = null)
    {
        string text = message ?? MessageText.Text;
        if (text.Length == 0)
        {
            text = "connection failed";
        }

        _life.Ended();
        ConnectScreen.Visibility = Visibility.Collapsed;
        TerminalCard.Visibility = Visibility.Visible;
        RdpCard.Visibility = Visibility.Collapsed;
        SetBadge("failed", BadBrush);
        SetStatus(text, BadBrush);
        ShowPhase();
        if (!_endSaid)
        {
            _endSaid = true;
            if (_terminal is not null && !IsRdp)
            {
                ShowNotice($"[{text} · press r to retry]\r\n");
                FocusTerminalByItself();
            }
        }
    }

    /// <summary>Shows what the tab is doing. Call it after setting the texts, as the RDP card takes its reason from them.</summary>
    /// <param name="cancelled">The running connect was cancelled in the form, so the ways on show while it
    /// ends.</param>
    private void ShowPhase(bool cancelled = false)
    {
        CancelConnectButton.Visibility = IsConnecting ? Visibility.Visible : Visibility.Collapsed;
        RefreshFormButtons();
        bool show = !IsFormShown && (cancelled || _life.Phase is TabPhase.Waiting or TabPhase.Ended);
        if (!show)
        {
            CancelRdpCauseCheck();
        }

        StatusLinks.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        StatusStop.Visibility = _life.Phase == TabPhase.Waiting ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            // A local program is restarted, a connection is reconnected (PLAN.md 3.15).
            string wayOn = IsLocal ? "Restart" : "Reconnect";
            StatusReconnect.Content = wayOn;
            AutomationProperties.SetName(StatusReconnect, wayOn);
        }

        FitStatusLinks();

        // An ended RDP tab also shows the reason in the middle of its area (PLAN.md 3.13).
        bool card = show && IsRdp;
        RdpEndedCard.Visibility = card ? Visibility.Visible : Visibility.Collapsed;
        if (card)
        {
            RdpEndedTitle.Text = TabTitle;
            ShowRdpEndedText(_rdpEndReason.Length > 0 ? _rdpEndReason : StatusText.Text, _rdpEndReason.Length > 0 && _rdpEndFromControl);
            if (IsActive && (!MayAsk || Window.GetWindow(this) is not MainWindow { TabMayTakeKeyboard: false }))
            {
                RdpEndedReconnect.Focus();
            }
        }
    }

    /// <summary>A narrow waiting tab hides Edit Session…, then Reconnect, and keeps Stop. The tab's menu has both, and r retries.</summary>
    private void FitStatusLinks()
    {
        StatusEditSession.Visibility = Visibility.Visible;
        StatusReconnect.Visibility = Visibility.Visible;
        if (StatusLinks.Visibility != Visibility.Visible || StatusStop.Visibility != Visibility.Visible)
        {
            return;
        }

        // The tab's width is used, as the bar grows with what does not fit.
        double room = Surface.ActualWidth - StatusBar.Margin.Left - StatusBar.Margin.Right - (_findOpen ? FindBar.LeastWidth : 0);
        foreach (Button button in new[] { StatusEditSession, StatusReconnect })
        {
            StatusLinks.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (StatusLinks.DesiredSize.Width <= room)
            {
                return;
            }

            button.Visibility = Visibility.Collapsed;
        }
    }

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SaveOffer_Room(sender, e);
        FitStatusLinks();
    }

    /// <summary>The find bar's width is only known after layout.</summary>
    private void FindBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitStatusLinks();

    /// <summary>The session ended but the tab's content stays. The status says why and offers the ways on.</summary>
    private void ShowEnded(string reason, string badge, Brush brush, bool gaveUp = false)
    {
        StopReconnect();
        _life.Ended(gaveUp);
        HideSaveOffer();
        _connectFromForm = false;
        _endSaid = true;
        SetBadge(badge, brush);
        SetStatus($"{(IsLocal ? "ended" : "disconnected")} · {reason}", brush);
        ShowPhase();
        if (_terminal is not null && !IsRdp) // for RDP the ended card has the keyboard
        {
            FocusTerminalByItself();
        }
    }

    private void StatusReconnect_Click(object sender, RoutedEventArgs e) =>
        WatchAction(StatusReconnect_ClickAsync(sender, e), "reconnecting");

    private async Task StatusReconnect_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (IsConnecting || IsConnected)
        {
            return;
        }

        _retryTimer?.Stop(); // the old wait must not count
        _connectFromForm = false; // the tab asks for what is missing, not a form
        _life.Paused();
        ShowPhase();
        _endSaid = true;
        if (_typedSecret != TypedSecretKind.None)
        {
            await RetryAnewAsync("reconnecting");
            return;
        }

        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        if (FormIsRdp)
        {
            // RDP reconnects once. Its control handles any retries.
            if (_rdpSession is { } rdpSession)
            {
                _ = await ConnectRdpAsync(rdpSession);
            }

            return;
        }

        await RetryAsync();
    }

    /// <summary>Whether Reconnect All takes this tab: a connection's tab that shows Reconnect (PLAN.md 3.7).</summary>
    internal bool CanReconnect => !IsLocal && !IsFormShown && _life.Phase is TabPhase.Waiting or TabPhase.Ended;

    /// <summary>Reconnect All does the same as the tab's own Reconnect.</summary>
    internal void ReconnectFromMenu()
    {
        if (CanReconnect)
        {
            StatusReconnect_Click(this, new RoutedEventArgs());
        }
    }

    /// <summary>Whether the tab menu's Reconnect can act on this tab (PLAN.md 3.7).</summary>
    internal bool CanReconnectFromTabMenu =>
        !IsLocal && !IsConnecting && !IsFormShown && !AsksRdpLogin && (CanReconnect || IsConnected);

    /// <summary>Reconnects an ended tab, or drops a live connection and connects again.</summary>
    internal void ReconnectFromTabMenu()
    {
        if (!CanReconnectFromTabMenu)
        {
            return;
        }

        if (CanReconnect)
        {
            ReconnectFromMenu();
            return;
        }

        if (IsRdp)
        {
            WatchAction(DropAndReconnectFromTabMenuAsync(), "reconnecting");
            return;
        }

        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        _ = window.Ask(new Question
        {
            Text = $"reconnect {TabTitle}? what runs in it ends",
            Action = "Reconnect",
            OnYes = () => WatchAction(DropAndReconnectFromTabMenuAsync(), "reconnecting"),
            Tab = this,
            Source = QuestionSource.User,
        });
    }

    private async Task DropAndReconnectFromTabMenuAsync()
    {
        if (IsClosed)
        {
            return;
        }

        if (IsConnected)
        {
            _connectFromForm = false;
            await DropLiveConnectionAsync();
        }

        if (!IsClosed)
        {
            StatusReconnect_Click(this, new RoutedEventArgs());
        }
    }

    private void StatusEditSession_Click(object sender, RoutedEventArgs e) => ShowForm();
    private void StatusStop_Click(object sender, RoutedEventArgs e) => StopWaitingToReconnect();

    /// <summary>
    /// Asks before Connect or Save &amp; Connect replaces a live connection. Cancel changes nothing. Reconnect closes
    /// the form and connects again in this tab.
    /// </summary>
    private void AskReconnect()
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return;
        }

        var question = new Question
        {
            Text = $"reconnect {TabTitle} with these settings?",
            Action = "Reconnect",
            OnYes = () => WatchAction(ReconnectNowAsync(), "reconnecting"),
            Tab = this,
            Source = QuestionSource.User,
            AllowOverModal = true,
        };
        if (window.Ask(question))
        {
            _reconnectQuestion = question;
        }
    }

    private async Task ReconnectNowAsync()
    {
        if (!FormCanConnect())
        {
            return; // the form changed after the question was asked
        }

        _connectFromForm = false;
        HideForm();
        if (FormIsRdp)
        {
            // The question says "with these settings", so the form is read as Connect reads it.
            string formName = FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab";
            _ = TryReadForm(formName, out SavedSession rdpSession, out _);
            await DropLiveConnectionAsync();
            GoToOwnWindow();
            _ = await ConnectRdpAsync(rdpSession);
            return;
        }

        await DropLiveConnectionAsync();
        _tabForwards = [.. _formForwards]; // they are the tab's forwards from now on
        _savedForwards = null;
        LeaveForwardsGroup();
        GoToOwnWindow();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    /// <summary>Drops the live connection but does not end the tab (PLAN.md 3.7).</summary>
    private async Task DropLiveConnectionAsync()
    {
        if (_rdpView is not null) // the form may show the other protocol by now
        {
            DisposeRdpView();
            _life.Paused();
            ResetActivity();
            RefreshActivityMark();
            ShowPhase();
            return;
        }

        Session? old = _session;
        if (old is not null)
        {
            old.ShellEndedAtOnce -= OnShellEndedAtOnce;
            old.DataReceived -= _bridge.Output; // the old shell may print until it has closed
            old.DataReceived -= NoteShellFirstOutput;
            old.ForwardsChanged -= OnForwardsChanged;
            old.AgentSignatureUsed -= OnAgentSignatureUsed;
            old.ChannelRefused -= OnChannelRefused;
            old.SharedLeft -= OnSharedLeft;
            old.Backlog.Full -= OnBacklogFull;
        }

        StopLog(update: false); // one file per connection (PLAN.md 4.1)
        _session = null; // from here on OnSessionClosed ignores its end
        _bridge.Shell = null;
        _life.Paused();
        StopLatencyTimer();
        if (old is not null)
        {
            SetStatus("closing the old connection…", DimBrush); // this takes some seconds on a dead line
            StartBusy();
            await DisposeSessionAsync(old);
            StopBusy();
        }

        ResetActivity();
        RefreshActivityMark();
        ResetTerminalModes();
    }

    /// <summary>A session that is no longer the tab's, or never became it, ends nothing here.</summary>
    private void OnSessionClosed(Session session, string reason)
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsClosed)
            {
                return;
            }

            if (IsConnecting)
            {
                // The shell ended before the tab had its session, so the connect handles it as its next step.
                _closedInConnect = reason;
                return;
            }

            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            StopLog(update: false);
            _session = null;
            StopLatencyTimer();
            session.ForwardsChanged -= OnForwardsChanged;
            session.AgentSignatureUsed -= OnAgentSignatureUsed;
            session.ChannelRefused -= OnChannelRefused;
            session.SharedLeft -= OnSharedLeft;

            _bridge.Shell = null;
            _life.Paused(); // whether it retries or has ended is decided below
            TakeSavedForwards();
            if (!IsFormShown || FormForwardsText == _formFilled.Forwards)
            {
                SyncFormForwards(); // forwards that are being edited are kept
            }

            TabForwardsChanged?.Invoke();
            ResetActivity();
            RefreshActivityMark();
            _ = DisposeSessionAsync(session);
            ResetTerminalModes();
            if (session.ConnectionLost)
            {
                StartReconnect(reason);
                return;
            }

            bool localFailure = reason.StartsWith("terminal handler failed:", StringComparison.Ordinal) ||
                reason.StartsWith("cannot send to the server:", StringComparison.Ordinal);
            Brush brush = !localFailure && reason.Contains("closed", StringComparison.OrdinalIgnoreCase) ? DimBrush : BadBrush;
            ShowEnded(reason, localFailure ? "failed" : "closed", brush);

            // An exit or logout is never retried by itself. The terminal and status line say how to come back (PLAN.md
            // 3.7).
            ShowNotice($"\r\n[{reason} · press r to reconnect]\r\n");
            SetStatus($"disconnected · {reason} · press r to reconnect", brush);
            ShowMessage(string.Empty, "Dim");
        });
    }

    private static TimeSpan? SecondsFromEnvironment(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static string Describe(TimeSpan span) =>
        span.TotalMinutes >= 1 && span.Seconds == 0
            ? span.TotalMinutes == 1 ? "1 minute" : $"{span.TotalMinutes:0} minutes"
            : $"{span.TotalSeconds:0} s";

    /// <summary>The reconnect settings are read wherever a reconnect starts, also after `exit`.</summary>
    private void ReadRetrySettings()
    {
        AppSettings settings = AppSettings.Current;
        _retryDelays = settings.ReconnectDelaysSeconds;
        _retryGiveUp = RetryGiveUp ?? TimeSpan.FromMinutes(settings.ReconnectGiveUpMinutes);
    }

    /// <summary>
    /// For a connection that broke, not one ended by exit or Disconnect. The tab retries by itself if automatic
    /// reconnect is on and no secret was typed (PLAN.md 3.7).
    /// </summary>
    private void StartReconnect(string reason)
    {
        HideSaveOffer();
        _retryTimer?.Stop();
        _retryTimer = null; // the last attempt left its timer, and a tab waiting for r has none
        _endSaid = true;
        _connectFromForm = false;
        if (Stopwatch.GetElapsedTime(_connectedAt) >= ReconnectSchedule.LastingConnection)
        {
            // Not reset earlier, or a server that drops every login would never be given up.
            _retrySpent = TimeSpan.Zero;
            _retryAttempt = 0;
        }

        FocusTerminalByItself(); // the save offer's button may have had the focus
        AppSettings settings = AppSettings.Current;
        ReadRetrySettings();
        if (_typedSecret != TypedSecretKind.None || !settings.ReconnectAutomatically)
        {
            _life.Ended();
            SetBadge("closed", BadBrush);
            ShowNotice($"\r\n[connection lost: {reason} · press r to reconnect]\r\n");
            SetStatus($"disconnected · {reason} · press r to reconnect", BadBrush);
            ShowPhase();
            return;
        }

        if (ReconnectSchedule.GiveUpReached(_retrySpent, _retryGiveUp))
        {
            // The tab did reconnect, and then lost the connection again.
            ShowNotice($"\r\n[connection lost: {reason} · given up after {Describe(_retryGiveUp)} · press r to retry]\r\n");
            ShowEnded(reason, "closed", BadBrush, gaveUp: true);
            return;
        }

        TimeSpan first = RetryInterval ?? ReconnectSchedule.DelayFor(_retryAttempt + 1, _retryDelays);
        SetBadge("retrying", AccBrush);
        ShowNotice($"\r\n[connection lost: {reason} · reconnecting in {Describe(first)} · r retries now · Escape stops]\r\n");
        SetStatus($"disconnected · {reason} · reconnecting in {Describe(first)}", BadBrush);
        ScheduleRetry();
    }

    private void ScheduleRetry()
    {
        _retryTimer?.Stop();
        TimeSpan delay = RetryInterval ?? ReconnectSchedule.DelayFor(_retryAttempt + 1, _retryDelays);
        _retryTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = delay };
        _retryTimer.Tick += (_, _) => WatchAction(RetryOnTimeAsync(delay), "reconnecting");
        _retryTimer.Start();
        _life.WaitsForNextTry();
        ShowPhase();
    }

    private async Task RetryOnTimeAsync(TimeSpan delay)
    {
        _retryTimer?.Stop();
        if (_life.Phase != TabPhase.Waiting)
        {
            return; // another connect has taken the tab
        }

        if (IsFormShown)
        {
            // A half-edited form is never tried. The next tick looks again, and this wait is not counted.
            ScheduleRetry();
            return;
        }

        _retrySpent += delay; // the delay, not elapsed time, as the PC may have slept

        await RetryAsync();
    }

    private async Task RetryAsync()
    {
        if (IsClosed || IsConnecting || IsConnected)
        {
            return;
        }

        if (IsLocal)
        {
            StopReconnect();
            _ = await StartLocalAsync();
            return;
        }

        _retryAttempt++;
        _retryFailure = null;
        _attemptAsked = false;
        _connectFromForm = false; // missing things are asked in the terminal
        _connectCancel?.Dispose();
        _connectCancel = null; // an earlier attempt's cancel does not apply
        SetStatus($"reconnecting · attempt {_retryAttempt}", WarnBrush);
        long started = Stopwatch.GetTimestamp();
        if (await ConnectAsync(retrying: true))
        {
            CountAttempt(started); // in case the connection does not last
            if (!IsConnected)
            {
                return; // lost again at once, and that started its own reconnect
            }

            _bridge.Show($"[reconnected after {_retryAttempt} {(_retryAttempt == 1 ? "attempt" : "attempts")}]\r\n");
            StopReconnect();
            return;
        }

        if (IsClosed)
        {
            return;
        }

        // Cancel or Escape while connecting ends the reconnect (PLAN.md 2.3, 3.7). r or Reconnect starts it again.
        if (_retryFailure is { Cancelled: true } || _connectCancel?.IsCancellationRequested == true)
        {
            _bridge.Show("[reconnect cancelled · press r to retry]\r\n");
            ShowEnded("connect cancelled", "failed", BadBrush);
            return;
        }

        if (_retryFailure is null)
        {
            // Some ends are not connection failures: Escape at Username:, a declined network key or a jump host that is
            // no longer saved. The tab waits for Reconnect and is not retried (PLAN.md 3.7).
            _retryTimer?.Stop();
            _retryTimer = null;
            _life.Ended();
            _endSaid = true;
            ShowPhase();
            return;
        }

        string why = _retryFailure?.Message ?? StatusText.Text;
        if (_retryFailure is { Retryable: false } refusedRetry)
        {
            // The login or host key was refused, so another try would fail too.
            StopReconnect();
            ShowNotice($"[reconnect refused: {why} · press r to retry]\r\n");
            ShowEnded(why, "failed", BadBrush);
            if (refusedRetry.ChangedHostKey is { } changedKey)
            {
                // The question is asked again after the ended tab has taken its focus.
                AskReplaceChangedHostKey(changedKey);
            }

            return;
        }

        if (_attemptAsked)
        {
            // The attempt asked a question and then the connection was lost. Nobody may be there, and retrying would
            // ask again and again (PLAN.md 3.7).
            ShowNotice($"[could not reconnect: {why} · press r to retry]\r\n");
            ShowEnded(why, "closed", BadBrush);
            return;
        }

        // Every other failure above has ended the reconnect, and the next one starts at zero.
        CountAttempt(started);
        if (ReconnectSchedule.GiveUpReached(_retrySpent, _retryGiveUp))
        {
            ShowNotice($"[could not reconnect for {Describe(_retryGiveUp)}: {why} · press r to retry]\r\n");
            ShowEnded(why, "closed", BadBrush, gaveUp: true);
            return; // it waits for r, or for the network
        }

        TimeSpan next = RetryInterval ?? ReconnectSchedule.DelayFor(_retryAttempt + 1, _retryDelays);
        SetStatus($"disconnected · {why} · attempt {_retryAttempt} · next in {Describe(next)}", BadBrush);
        ScheduleRetry();
    }

    private void CountAttempt(long started)
    {
        TimeSpan wakeWait = WakeMacField.Text.Trim().Length > 0
            ? TimeSpan.FromSeconds(FormWakeWait() ?? Wake.DefaultWaitSeconds)
            : TimeSpan.Zero;
        _retrySpent = ReconnectSchedule.AddAttempt(_retrySpent, Stopwatch.GetElapsedTime(started), wakeWait);
    }

    private void StopReconnect()
    {
        _retryTimer?.Stop();
        _retryTimer = null;
        _endSaid = false;
    }

    /// <summary>Escape and Stop end a tab that waits for its next attempt. r and Reconnect still work.</summary>
    private void StopWaitingToReconnect()
    {
        if (_life.Phase != TabPhase.Waiting)
        {
            return;
        }

        ShowNotice("[reconnect stopped · press r to retry]\r\n");
        ShowEnded("reconnect stopped · press r to reconnect", "closed", DimBrush);
    }

    /// <summary><c>r</c> reconnects now and restarts the schedule and give-up time. Escape gives up.</summary>
    private void OnInputWithoutSession(string text)
    {
        if (_login.Feed(text))
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (_life.Phase is not (TabPhase.Waiting or TabPhase.Ended))
            {
                return;
            }

            if (text == "\u001b")
            {
                StopWaitingToReconnect();
            }
            else if (text is "r" or "R")
            {
                WatchAction(RetryAnewAsync(IsLocal ? "restarting" : "reconnecting"), "reconnecting");
            }
        });
    }

    /// <summary>Tries now, with the schedule and give-up time starting again.</summary>
    private async Task RetryAnewAsync(string says)
    {
        _retryTimer?.Stop();
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        _bridge.Show($"[{says}]\r\n");
        await RetryAsync();
    }

    /// <summary>
    /// When the network is back or the PC woke, this acts like <c>r</c>, but only for a tab that waits for a retry or
    /// gave up after the give-up time, with no form open (PLAN.md 3.7).
    /// </summary>
    internal void ReconnectByItself(string why) =>
        WatchAction(ReconnectByItselfAsync(why), "reconnecting");

    private async Task ReconnectByItselfAsync(string why)
    {
        bool waits = _life.Phase == TabPhase.Waiting;
        if ((waits || _life.GaveUp) && !IsFormShown && !FormIsRdp &&
            AppSettings.Current.ReconnectAutomatically)
        {
            await RetryAnewAsync(waits ? "reconnecting" : $"{why} · reconnecting");
        }
    }
}
