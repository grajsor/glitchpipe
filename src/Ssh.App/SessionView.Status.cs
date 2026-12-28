using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Ssh.App;

public partial class SessionView
{
    private readonly object _agentStatusGate = new();
    private bool _agentStatusPending;
    private DateTime _agentStatusShown;
    private volatile TaskCompletionSource<bool>? _agentAnswer;
    private (Session Session, string Word)? _unseenRefusal;
    private int _latencyTicks;

    /// <summary>What full screen changes in the RDP card and the status line's row, to put it back afterwards.</summary>
    private Thickness _rdpCardPadding;
    private Thickness _rdpCardBorder;
    private Thickness _rdpCardMargin;
    private GridLength _statusRowHeight;

    /// <param name="keepPassingWord">A passing word stays for its time, and the new line waits under it.</param>
    private void UpdateConnectedStatus(bool keepPassingWord = false)
    {
        if (_local is { } local)
        {
            string localWarnings =
                (_logFailure.Length > 0 ? $" · {_logFailure}" : string.Empty) +
                (_clipboardBlocked ? " · clipboard write blocked" : string.Empty);
            string localDetails = _log is not null ? " · logging" : string.Empty;
            string localVisible = $"running · {local.ProgramName}{localWarnings}{localDetails}";
            string localFull =
                $"{localVisible} · {local.CommandLine} · in {local.Folder} · {_columns}×{_rows} · " +
                $"{(local.Bundled ? "bundled ConPTY" : "Windows' ConPTY")}" +
                (_log is not null ? $" · logging to {_log.Path}" : string.Empty);
            SetStatus(localVisible, localWarnings.Length > 0 ? WarnBrush : DimBrush, localFull);
            return;
        }

        if (_session is not { } session)
        {
            return;
        }

        string hostKey = string.IsNullOrEmpty(session.HostKeyAlgorithm) ? "host key" : session.HostKeyAlgorithm;
        bool agentForwarded = session.AgentForwarded && AppSettings.Current.AgentForwarding;
        string warnings =
            session.OlderWarning +
            (session.RefusedEnvironment.Count > 0 ? $" · env not accepted: {string.Join(", ", session.RefusedEnvironment)}" : string.Empty) +
            (session.FailedForwards.Count > 0 ? $" · fwd failed: {string.Join(", ", session.FailedForwards)}" : string.Empty) +
            string.Concat(session.Forwards
                .Where(forward => forward.Status == ForwardStatus.Refused)
                .Select(forward => $" · fwd {forward.Forward.Display}: target refused")) +
            (session.ExposedForwards.Count > 0 ? $" · exposed beyond this machine: {string.Join(", ", session.ExposedForwards)}" : string.Empty) +
            (agentForwarded && session.AgentForwardedAllKeys ? " · agent forwarded · every key" : string.Empty) +
            (!_agentWanted || !session.HasShell || agentForwarded ? string.Empty
                : !AppSettings.Current.AgentForwarding ? " · agent forwarding off in settings"
                : session.AgentForwardingAsked ? " · agent forwarding refused"
                : " · agent forwarding after a reconnect") +
            (_x11Asked is not null && session.HasShell && !session.X11Forwarded ? " · X11 forwarding refused" : string.Empty) +
            (_inputToTabs > 0 ? $" · input to {_inputToTabs} tabs" : string.Empty) +
            (ShowsLeftOutMark ? " · left out of the input to all tabs" : string.Empty) +
            (_logFailure.Length > 0 ? $" · {_logFailure}" : string.Empty) +
            (_clipboardBlocked ? " · clipboard write blocked" : string.Empty);
        string details =
            (agentForwarded && !session.AgentForwardedAllKeys
                ? session.AgentForwardedHasKey ? " · agent forwarded · 1 key" : " · agent forwarded · no key"
                : string.Empty) +
            (session.X11Forwarded ? $" · X11 to {_x11Asked}" : string.Empty) +
            (_delegationAsked ? " · kerberos ticket delegated" : string.Empty) +
            (session.JumpDisplay.Length > 0 ? $" · via jump {session.JumpDisplay}" : string.Empty) +
            (session.ProxyDisplay.Length > 0 ? $" · via {session.ProxyDisplay}" : string.Empty) +
            (session.CompressionAlgorithm == "zlib@openssh.com" ? " · zlib" : string.Empty) +
            (_log is not null ? " · logging" : string.Empty) +
            (session.ActiveForwards.Count > 0 ? $" · fwd {string.Join(", ", session.ActiveForwards)}" : string.Empty) +
            (session.AgentSignatures > 0 ? $" · agent used {session.AgentSignatures.ToString(CultureInfo.InvariantCulture)}×" : string.Empty);

        string shared = !session.IsShared ? string.Empty
            : _sharedWith.Length > 0 ? $" · shared with {_sharedWith}"
            : $" · shared with {session.SharedCount - 1} more";
        // The same host format as the "connecting to" line, without the user.
        string hostDisplay = SavedSession.TargetOf(string.Empty, session.Host, session.Port)[1..];
        string visible = $"connected{(session.HasShell ? string.Empty : " · no shell")} · {hostDisplay}{shared}{warnings}{details}";
        string terminal = session.HasShell ? $" · {session.TerminalType} · {_columns}×{_rows}" : string.Empty;
        string refusalReasons = string.Concat(session.Forwards
            .Where(forward => forward.Status == ForwardStatus.Refused)
            .Select(forward => $" · fwd {forward.Forward.Display}: target refused ({forward.Reason})"));
        string full =
            $"{visible} · {session.KeyExchangeAlgorithm} · {session.CipherAlgorithm} · " +
            $"{hostKey} {session.HostKeyFingerprint}{session.OlderDetails}{terminal}{refusalReasons}" +
            (_log is not null ? $" · logging to {_log.Path}" : string.Empty);
        Brush brush = warnings.Length > 0 || (session.HasShell && (session.AgentForwardingAsked || _x11Asked is not null)) || _delegationAsked
            ? WarnBrush
            : DimBrush;
        if (keepPassingWord && _underPassingWord is not null)
        {
            _underPassingWord = (visible, brush, full);
            return;
        }

        SetStatus(visible, brush, full);
    }

    /// <summary>
    /// Asks before a forwarded signature (PLAN.md 3.10), while the agent channel's thread waits. No answer in 60 s is a
    /// deny, and so is the end of the asking program. "Allow for This Connection" stops the asking until the connection
    /// ends. A held key (2.1) is asked about even with the setting off.
    /// </summary>
    private bool AskAgentSign(Session session, SignQuestion question)
    {
        // The setting is read each time, so a change applies to live connections.
        bool held = NewHostKeys.Holds(session.HostKeyId);
        if ((!AppSettings.Current.AskBeforeAgentSigns && !held) || session.AgentSigningAllowed)
        {
            return true;
        }

        string key = SshAgent.CommentFor(question.KeyBlob) is { Length: > 0 } comment
            ? comment
            : KnownHosts.Fingerprint(question.KeyBlob);
        string server = session.Host.Length > 0 ? session.Host : session.HostKeyId.Split(' ')[0]; // it can ask before the shell is open
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agentAnswer = answer;
        var asked = new Question
        {
            Text = $"{server} asks your agent to sign with {key}{(held ? " · its host key is new" : string.Empty)}",
            Action = "Allow",
            Tab = this,
            Source = QuestionSource.App,
            OnYes = () => answer.TrySetResult(true),
            OnCancel = () => answer.TrySetResult(false),
            More =
            [
                new QuestionChoice("Allow for This Connection", () =>
                {
                    if (AppSettings.Current.AgentForwarding)
                    {
                        NewHostKeys.Trust(session.HostKeyId);
                        session.AllowAgentSigning(); // if forwarding was switched off, this counts as Deny and keeps nothing
                    }

                    answer.TrySetResult(true);
                }),
            ],
        };

        using CancellationTokenRegistration gone = question.Gone.Register(() => answer.TrySetResult(false));
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsClosed && !answer.Task.IsCompleted && Window.GetWindow(this) is MainWindow window && window.Ask(asked))
            {
                return;
            }

            // The program or the tab is gone, so it is denied.
            answer.TrySetResult(false);
        });

        if (!answer.Task.Wait(TimeSpan.FromSeconds(60)) || question.Gone.IsCancellationRequested)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (Window.GetWindow(this) is MainWindow window)
                {
                    window.RemoveQuestion(asked, keepsKeyboard: true);
                }
            });
            return false;
        }

        // An Allow does not count if forwarding was switched off while the question was open.
        return answer.Task.Result && AppSettings.Current.AgentForwarding;
    }

    /// <summary>
    /// The closing tab denies its agent question, and later ones go to another tab on the connection. The hook is
    /// removed first, or the next question would be asked here, unseen.
    /// </summary>
    internal void LeaveAgentQuestions()
    {
        if (_session is { } session)
        {
            session.AgentSignQuestion = null;
        }

        _agentAnswer?.TrySetResult(false);
    }

    /// <summary>
    /// Shows a notice in the terminal. Its reason may come from the server before the host key is checked, so control
    /// characters are shown as text and never obeyed.
    /// </summary>
    private void ShowNotice(string text) =>
        _bridge.Show(string.Join("\r\n", text.Split("\r\n").Select(FileWords.Visible)));

    /// <summary>The terminal's input buffer filled, so some input was not sent (PLAN.md 3.7).</summary>
    private void OnBacklogFull() => _bridge.Show("\r\n[input backlog full · some input was not sent]\r\n");

    /// <summary>Rebuilds the status at most four times a second, and always shows the newest count (PLAN.md 3.10).</summary>
    private void OnAgentSignatureUsed()
    {
        lock (_agentStatusGate)
        {
            if (_agentStatusPending)
            {
                return;
            }

            TimeSpan wait = TimeSpan.FromMilliseconds(250) - (DateTime.UtcNow - _agentStatusShown);
            _agentStatusPending = true;
            _ = Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero).ContinueWith(
                _ =>
                {
                    lock (_agentStatusGate)
                    {
                        _agentStatusShown = DateTime.UtcNow;
                        _agentStatusPending = false;
                    }

                    if (!IsClosed)
                    {
                        // Signatures can come all the time, so a passing word, such as a refusal, is kept.
                        Dispatcher.BeginInvoke(() => UpdateConnectedStatus(keepPassingWord: true), DispatcherPriority.Background);
                    }
                },
                TaskScheduler.Default);
        }
    }

    /// <summary>Says that there are too many agent or X11 connections. A hidden tab says it once it is shown (PLAN.md 3.10).</summary>
    private void OnChannelRefused(string word) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (IsClosed || _session is not { } session)
        {
            return;
        }

        _unseenRefusal = (session, word);
        if (IsShown)
        {
            SayUnseenRefusal();
        }
    });

    private void SayUnseenRefusal()
    {
        if (_unseenRefusal is var (session, word) && session == _session)
        {
            SayInPassing(word);
        }

        _unseenRefusal = null;
    }

    private void UpdateAgentForwardingState()
    {
        if (AgentAllKeysCheck is null || ForwardAgentCheck is null)
        {
            return;
        }

        // If Settings forbid forwarding, both boxes are hidden and the note says why. Else "every key" is greyed while
        // "forward agent" is off. It keeps its value, but is saved only with forward agent on (DESIGNGUIDE 11).
        bool global = AppSettings.Current.AgentForwarding;
        bool on = ForwardAgentCheck.IsChecked == true;
        ForwardAgentCheck.Visibility = global ? Visibility.Visible : Visibility.Collapsed;
        AgentAllKeysCheck.Visibility = global ? Visibility.Visible : Visibility.Collapsed;
        AgentAllKeysCheck.IsEnabled = on;
        AgentForwardingNote.Visibility = global ? Visibility.Collapsed : Visibility.Visible;
    }

    private const int LatencyEverySeconds = 5;
    private const int PingTimeoutMilliseconds = 4000;

    /// <summary>After this long a late answer is no longer a figure: the line and the tab's mark say none comes.</summary>
    private static readonly TimeSpan SilentFrom = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Measures the latency every 5 s and shows it every second, so a late answer is seen growing. Background tabs are
    /// measured too.
    /// </summary>
    private void StartLatencyTimer()
    {
        if (_latencyTimer is null)
        {
            _latencyTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _latencyTimer.Tick += (_, _) => TickLatency();
        }

        _latencyTicks = 0;
        TickLatency();
        _latencyTimer.Start();
    }

    private void StopLatencyTimer()
    {
        _latencyTimer?.Stop();
        _pingSentAt = 0;
        _pingLast = null;
        _pingLost = false;
        _rdpReported = null;
        ServerSilent = false;
        SetLatency(string.Empty, string.Empty);
    }

    private void TickLatency()
    {
        if (_latencyTicks++ % LatencyEverySeconds == 0)
        {
            if ((_session ?? _rdpTunnel?.Session) is { } session)
            {
                session.MeasureRoundTrip();
            }
            else if (_rdpView is { } view && _rdpSession is { IsDirect: true } direct)
            {
                _ = PingRdpAsync(view, direct.Host);
            }
        }

        ShowLatency();
    }

    /// <summary>An empty text hides the figure.</summary>
    private void SetLatency(string text, string help, Brush? brush = null)
    {
        StatusLatency.Text = text;
        StatusLatency.Foreground = brush ?? DimBrush;
        StatusLatency.ToolTip = help.Length > 0 ? help : null;
        AutomationProperties.SetHelpText(StatusLatency, help);
        StatusLatency.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLatency()
    {
        ServerSilent = _session is { } own && own.NoAnswerFor >= SilentFrom; // an RDP tab has no mark
        if ((_session ?? _rdpTunnel?.Session) is { RoundTrip: { } roundTrip, LowestRoundTrip: { } lowest } session)
        {
            if (session.NoAnswerFor is var silent && silent >= SilentFrom)
            {
                string time = silent.TotalSeconds < 60 ? $"{(int)silent.TotalSeconds} s" : $"{(int)silent.TotalMinutes} min";
                SetLatency($"no answer for {time}", $"lowest {LatencyFigure(lowest)}", WarnBrush);
                return;
            }

            string to = session.RoundTripTo;
            SetLatency(
                to.Length > 0 ? $"latency · {LatencyFigure(roundTrip)} to {to}" : $"latency · {LatencyFigure(roundTrip)}",
                $"lowest {LatencyFigure(lowest)}");
        }
        else if (_pingLast is { } last)
        {
            TimeSpan waited = _pingSentAt == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_pingSentAt);
            SetLatency(
                _pingLost ? "latency · no answer" : $"latency · {LatencyFigure(waited > last ? waited : last)}",
                $"lowest {LatencyFigure(_pingLowest)}");
        }
        else if (_rdpReported is { } reported)
        {
            SetLatency(
                $"latency · {LatencyFigure(TimeSpan.FromMilliseconds(reported.Milliseconds))}",
                $"measured {reported.At.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}");
        }
        else
        {
            SetLatency(string.Empty, string.Empty);
        }
    }

    private static string LatencyFigure(TimeSpan span) =>
        span < TimeSpan.FromMilliseconds(1) ? "<1 ms" : $"{span.TotalMilliseconds:0} ms";

    /// <summary>
    /// Shows for a few seconds that a copy, paste, link or Full Screen failed, that the server set the clipboard or
    /// reset the screen, or where the keyboard went (PLAN.md 6).
    /// </summary>
    internal void SayInPassing(string text, Brush? brush = null)
    {
        var under = _underPassingWord ?? (StatusText.Text, StatusText.Foreground, AutomationProperties.GetHelpText(StatusText));
        SetStatus(text, brush ?? WarnBrush);
        FindNote.Text = text; // the find bar is in the line's place
        _underPassingWord = under;
        _passingTimer.Start();
    }

    /// <summary>Ends <paramref name="word"/> early, if it still shows.</summary>
    internal void EndPassingWord(string word)
    {
        if (StatusText.Text == word)
        {
            EndPassingWord();
        }
    }

    private void EndPassingWord()
    {
        if (_underPassingWord is var (text, brush, full))
        {
            SetStatus(text, brush, full);
        }
    }

    private void SetStatus(string text, Brush brush, string? full = null)
    {
        // This text is newer than a passing word, which must not come back over it.
        _passingTimer.Stop();
        _underPassingWord = null;
        FindNote.Text = string.Empty;
        StatusText.Text = text;
        StatusText.Foreground = brush;
        string help = full ?? text;
        StatusText.ToolTip = help;
        AutomationProperties.SetHelpText(StatusText, help);
        StatusTextChanged?.Invoke();
    }

    /// <summary>The second line of the full-screen strip (PLAN.md 3.13).</summary>
    internal string FullScreenStatus => StatusText.Text;

    internal event Action? StatusTextChanged;

    internal void SetFullScreen(bool on)
    {
        if (on)
        {
            _statusRowHeight = Surface.RowDefinitions[1].Height;
            Surface.RowDefinitions[1].Height = new GridLength(0);
            StatusBar.Visibility = Visibility.Hidden;
        }
        else
        {
            Surface.RowDefinitions[1].Height = _statusRowHeight;
            StatusBar.Visibility = Visibility.Visible;
        }

        if (on)
        {
            _rdpCardPadding = RdpCard.Padding;
            _rdpCardBorder = RdpCard.BorderThickness;
            _rdpCardMargin = RdpCard.Margin;
            RdpCard.Padding = new Thickness(0);
            RdpCard.BorderThickness = new Thickness(0);
            RdpCard.Margin = new Thickness(-2);
        }
        else
        {
            RdpCard.Padding = _rdpCardPadding;
            RdpCard.BorderThickness = _rdpCardBorder;
            RdpCard.Margin = _rdpCardMargin;
        }

        // The control's FullScreen property stays off. If set, it shows its own connection bar despite
        // DisplayConnectionBar, and that bar's "connection information" ends the process (PLAN.md 3.13). Ctrl+Alt+Break
        // toggles full screen without it.
    }

    internal event Action<bool>? FullScreenRequested;

    /// <summary>Ctrl+Alt with an arrow in an RDP tab with <c>leaveKeys</c>.</summary>
    internal event Action<DropSide>? LeaveRequested;

    internal void FocusFullScreenDesktop()
    {
        if (_rdpView is not null)
        {
            _rdpView.FocusDesktop();
        }
    }

    private void ShowMessage(string text, string color)
    {
        Brush brush = color switch
        {
            "Bad" => BadBrush,
            "Warn" => WarnBrush,
            "Ok" => OkBrush,
            _ => DimBrush,
        };
        if (IsConnected && text.Length > 0 && !IsFormShown)
        {
            // While connected no form is shown, so the status line shows the message until its next update.
            SetStatus(text, brush);
            return;
        }

        MessageText.Text = text;
        MessageText.Foreground = brush;
        Live.Announce(MessageText, routine: string.Equals(color, "Dim", StringComparison.Ordinal));
    }

    private void StartBusy()
    {
        BusyLine.Visibility = Visibility.Visible;
        SweepBusyLine(); // restarts the sweep if it was already showing
    }

    /// <summary>
    /// A Cylon sweep. The width is read again at each resize, as a tab not yet laid out has none. It keeps running
    /// during a login question, as the tab still waits. Hidden tabs do not sweep.
    /// </summary>
    private void SweepBusyLine()
    {
        if (!BusyLine.IsVisible)
        {
            BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
            return;
        }

        double travel = BusyLine.ActualWidth - BusySegment.Width;
        if (!SystemParameters.ClientAreaAnimation)
        {
            BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
            BusyTransform.X = Math.Max(0, travel / 2);
            return;
        }

        if (BusyLine.ActualWidth <= 0)
        {
            // The line is not laid out yet, so BusyLine_SizeChanged starts the sweep.
            return;
        }

        // About 0.9 s per 600 DIP each way, so a wide window does not go too fast.
        double seconds = Math.Max(0.6, Math.Max(travel, 0) / 600 * 0.9);
        var animation = new DoubleAnimation(0, Math.Max(travel, 0), TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        BusyTransform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void BusyLine_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            SweepBusyLine();
        }
    }

    private void BusyLine_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => SweepBusyLine();

    private void StopBusy()
    {
        BusyTransform.BeginAnimation(TranslateTransform.XProperty, null);
        BusyTransform.X = -180;
        BusyLine.Visibility = Visibility.Collapsed;
    }
}
