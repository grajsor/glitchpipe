using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// How a connection ends and comes back: the ways on in the status line, the retries, and Reconnect.
public partial class SessionView
{
    private IReadOnlyList<int> _retryDelays = ReconnectSchedule.DefaultDelays;
    private TimeSpan _retryGiveUp = TimeSpan.FromMinutes(ReconnectSchedule.DefaultGiveUpMinutes);

    // PLAN.md 3.7: the settings say the schedule; SSH_RECONNECT_INTERVAL /
    // SSH_RECONNECT_GIVEUP (seconds) are for tests and replace every delay and
    // the give-up time.
    private static readonly TimeSpan? RetryInterval = SecondsFromEnvironment("SSH_RECONNECT_INTERVAL");

    private static readonly TimeSpan? RetryGiveUp = SecondsFromEnvironment("SSH_RECONNECT_GIVEUP");

    /// <summary>An ended tab: it tries nothing by itself any more, and its form is closed.</summary>
    internal bool IsEnded => _life.Phase == TabPhase.Ended && !IsFormShown;

    /// <summary>A failure outside the dialog ends the tab: failed pill, the reason on the status line and the two ways on.</summary>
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

    /// <summary>
    /// Shows what the tab is doing: Cancel while it connects, and an ended tab's Reconnect and Edit Session… (design 10),
    /// with Stop while it waits for the next try. Called after the texts: a remote desktop's card takes its reason from them.
    /// </summary>
    /// <param name="cancelled">The connect that runs was cancelled in the form: the tab has its ways on while that ends.</param>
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
            // A local program starts again; a connection reconnects (PLAN.md 3.15).
            string wayOn = IsLocal ? "Restart" : "Reconnect";
            StatusReconnect.Content = wayOn;
            AutomationProperties.SetName(StatusReconnect, wayOn);
        }

        FitStatusLinks();

        // An ended RDP tab says why in the middle of its area too (PLAN.md 3.13).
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

    /// <summary>
    /// Where a waiting tab is too narrow for its three buttons, and for the find bar beside them, Edit Session…
    /// goes, then Reconnect: Stop stays. The tab's menu has both, and r retries.
    /// </summary>
    private void FitStatusLinks()
    {
        StatusEditSession.Visibility = Visibility.Visible;
        StatusReconnect.Visibility = Visibility.Visible;
        if (StatusLinks.Visibility != Visibility.Visible || StatusStop.Visibility != Visibility.Visible)
        {
            return;
        }

        // The tab's width, not the bar's: the bar grows with what does not fit in it.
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

    /// <summary>The find bar's own width is known only once it was laid out.</summary>
    private void FindBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitStatusLinks();

    /// <summary>The session ended but the surface stays: the status says why and offers the two ways on.</summary>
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
        if (_terminal is not null && !IsRdp) // an ended remote desktop's card has the keyboard
        {
            FocusTerminalByItself();
        }
    }

    private async void StatusReconnect_Click(object sender, RoutedEventArgs e)
    {
        if (IsConnecting || IsConnected)
        {
            return;
        }

        _retryTimer?.Stop(); // its wait is not the new count's
        _connectFromForm = false; // what is missing is asked for in the tab, not in a form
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
            // An RDP tab reconnects once; its control owns any retry policy.
            if (_rdpSession is { } rdpSession)
            {
                _ = await ConnectRdpAsync(rdpSession);
            }

            return;
        }

        await RetryAsync();
    }

    /// <summary>Reconnect All takes this tab (PLAN.md 3.7): a connection's tab that shows Reconnect.</summary>
    internal bool CanReconnect => !IsLocal && !IsFormShown && _life.Phase is TabPhase.Waiting or TabPhase.Ended;

    /// <summary>Reconnect All: what this tab's own Reconnect does.</summary>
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

    /// <summary>The tab menu's Reconnect: reconnect an ended tab, or drop and connect a live one.</summary>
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
            _ = DropAndReconnectFromTabMenuAsync();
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
            OnYes = () => _ = DropAndReconnectFromTabMenuAsync(),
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
    /// Connect or Save &amp; Connect on a connected tab: the tab's question asks
    /// before the live connection is replaced. Cancel changes nothing; Reconnect
    /// closes the form and connects again in this tab as Reconnect does.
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
            OnYes = () => _ = ReconnectNowAsync(),
            Tab = this,
            Source = QuestionSource.User,
            AllowOverModal = true,
        };
        if (window.Ask(question))
        {
            _reconnectQuestion = question;
        }
    }

    /// <summary>Reconnect on demand: drop the live session, then connect again in this tab.</summary>
    private async Task ReconnectNowAsync()
    {
        if (!FormCanConnect())
        {
            return; // changed since the question was asked
        }

        _connectFromForm = false;
        HideForm();
        if (FormIsRdp)
        {
            // The question says "with these settings": read the form as Connect does.
            string formName = FormName.Text.Trim() is { Length: > 0 } typed ? typed : "tab";
            _ = TryReadForm(formName, out SavedSession rdpSession, out _);
            await DropLiveConnectionAsync();
            GoToOwnWindow();
            _ = await ConnectRdpAsync(rdpSession);
            return;
        }

        await DropLiveConnectionAsync();
        _tabForwards = [.. _formForwards]; // "with these settings": they are the tab's set from here on
        _savedForwards = null;
        LeaveForwardsGroup();
        GoToOwnWindow();
        _endSaid = true;
        _retrySpent = TimeSpan.Zero;
        ReadRetrySettings();
        _retryAttempt = 0;
        await RetryAsync();
    }

    /// <summary>Drops the tab's live connection without ending the tab (PLAN.md 3.7).</summary>
    private async Task DropLiveConnectionAsync()
    {
        if (_rdpView is not null) // what is connected: the form may say the other protocol by now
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
            old.DataReceived -= _bridge.Output; // its shell may print until it has closed
            old.DataReceived -= NoteShellFirstOutput;
            old.ForwardsChanged -= OnForwardsChanged;
            old.AgentSignatureUsed -= OnAgentSignatureUsed;
            old.ChannelRefused -= OnChannelRefused;
            old.SharedLeft -= OnSharedLeft;
            old.Backlog.Full -= OnBacklogFull;
        }

        StopLog(update: false); // one file per connection (PLAN.md 4.1)
        _session = null; // from here on its end is not the tab's: OnSessionClosed
        _bridge.Shell = null;
        _life.Paused();
        StopLatencyTimer();
        if (old is not null)
        {
            SetStatus("closing the old connection…", DimBrush); // some seconds on a line that is dead
            StartBusy();
            await DisposeSessionAsync(old);
            StopBusy();
        }

        ResetActivity();
        RefreshActivityMark();
        ResetTerminalModes();
    }

    /// <summary>A connection ended; one that is not the tab's any more, or never came to be, ends nothing here.</summary>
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
                // The shell ended before the tab had its session: the connect takes it as its next step.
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
            _life.Paused(); // whether it tries again or has ended is settled below
            TakeSavedForwards();
            if (!IsFormShown || FormForwardsText == _formFilled.Forwards)
            {
                SyncFormForwards(); // not over forwards being edited just now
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

            // An ending (exit, logout) is never retried on its own; the terminal
            // and the status line say how to come back (PLAN.md 3.7).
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

    /// <summary>The reconnect settings, read wherever a reconnect starts: after `exit` too (review F103).</summary>
    private void ReadRetrySettings()
    {
        AppSettings settings = AppSettings.Current;
        _retryDelays = settings.ReconnectDelaysSeconds;
        _retryGiveUp = RetryGiveUp ?? TimeSpan.FromMinutes(settings.ReconnectGiveUpMinutes);
    }

    /// <summary>
    /// The connection broke (not exit, not Disconnect): the terminal stays with
    /// its scrollback and says so. Without a typed secret, and with automatic
    /// reconnect on, it retries on its own; the delays and the give-up time are
    /// the settings' at this loss (PLAN.md 3.7).
    /// </summary>
    private void StartReconnect(string reason)
    {
        HideSaveOffer();
        _retryTimer?.Stop();
        _retryTimer = null; // the attempt that just connected left it: a tab that waits for r has none
        _endSaid = true;
        _connectFromForm = false;
        if (Stopwatch.GetElapsedTime(_connectedAt) >= ReconnectSchedule.LastingConnection)
        {
            // Not before: a server that drops the connection after every login would never be given up.
            _retrySpent = TimeSpan.Zero;
            _retryAttempt = 0;
        }

        FocusTerminalByItself(); // the save offer's button may have had the keyboard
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
            // It did reconnect, and lost it again.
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
        _retryTimer.Tick += async (_, _) =>
        {
            _retryTimer?.Stop();
            if (_life.Phase != TabPhase.Waiting)
            {
                return; // another connect took the tab: a remote desktop's from the form, say
            }

            if (IsFormShown)
            {
                // Never a try with a half-edited form: the next tick looks again, and this wait was not an attempt's.
                ScheduleRetry();
                return;
            }

            _retrySpent += delay; // its own length, not the time that passed: the PC may have slept

            await RetryAsync();
        };
        _retryTimer.Start();
        _life.WaitsForNextTry();
        ShowPhase();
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
        _connectFromForm = false; // r and the timer: what is missing is asked for in the terminal
        _connectCancel?.Dispose();
        _connectCancel = null; // an earlier attempt's cancel is not this one's
        SetStatus($"reconnecting · attempt {_retryAttempt}", WarnBrush);
        long started = Stopwatch.GetTimestamp();
        if (await ConnectAsync(retrying: true))
        {
            CountAttempt(started); // for a connection that does not last
            if (!IsConnected)
            {
                return; // lost again at once: that end has started its own reconnect
            }

            _bridge.Show($"[reconnected after {_retryAttempt} {(_retryAttempt == 1 ? "attempt" : "attempts")}]\r\n");
            StopReconnect();
            return;
        }

        if (IsClosed)
        {
            return;
        }

        // Cancel or Escape while it connects ends the reconnect (PLAN.md 2.3, 3.7);
        // r or Reconnect starts it again (review F009).
        if (_retryFailure is { Cancelled: true } || _connectCancel?.IsCancellationRequested == true)
        {
            _bridge.Show("[reconnect cancelled · press r to retry]\r\n");
            ShowEnded("connect cancelled", "failed", BadBrush);
            return;
        }

        if (_retryFailure is null)
        {
            // Escape at Username:, a declined network-key question or a jump
            // host that is no longer saved ends ConnectAsync without a
            // connection failure. Leave the tab as it ended, waiting for the
            // user's Reconnect, and do not schedule another attempt (PLAN.md 3.7).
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
            // Refused (auth, host key): another try would only fail again.
            StopReconnect();
            ShowNotice($"[reconnect refused: {why} · press r to retry]\r\n");
            ShowEnded(why, "failed", BadBrush);
            if (refusedRetry.ChangedHostKey is { } changedKey)
            {
                // A Reconnect asks again, after the ending has taken its focus.
                AskReplaceChangedHostKey(changedKey);
            }

            return;
        }

        if (_attemptAsked)
        {
            // The connection went with the question. Nobody may be there: on its own
            // it would ask again and again (PLAN.md 3.7).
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
            return; // waits for r, or the network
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

    /// <summary>Escape and Stop while the tab waits for its next attempt: it ends, and r and Reconnect still work.</summary>
    private void StopWaitingToReconnect()
    {
        if (_life.Phase != TabPhase.Waiting)
        {
            return;
        }

        ShowNotice("[reconnect stopped · press r to retry]\r\n");
        ShowEnded("reconnect stopped · press r to reconnect", "closed", DimBrush);
    }

    /// <summary><c>r</c> reconnects now (and starts the schedule and the give-up time again); Escape gives up.</summary>
    private void OnInputWithoutSession(string text)
    {
        if (_login.Feed(text))
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, async () =>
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
                await RetryAnewAsync(IsLocal ? "restarting" : "reconnecting");
            }
        });
    }

    /// <summary>Tries now, with the schedule and the give-up time from their start.</summary>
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
    /// The network is back or the PC has woken (<paramref name="why"/>): a tab that waits for its next attempt, or gave up
    /// after the give-up time, does what <c>r</c> does. No other does, nor one whose form is open (PLAN.md 3.7).
    /// </summary>
    internal async void ReconnectByItself(string why)
    {
        bool waits = _life.Phase == TabPhase.Waiting;
        if ((waits || _life.GaveUp) && !IsFormShown && !FormIsRdp &&
            AppSettings.Current.ReconnectAutomatically)
        {
            await RetryAnewAsync(waits ? "reconnecting" : $"{why} · reconnecting");
        }
    }
}
