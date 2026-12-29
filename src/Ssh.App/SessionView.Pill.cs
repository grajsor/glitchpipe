using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// What the tab's pill shows: titles, colour, badge and marks.
public partial class SessionView
{
    /// <summary>The title of a tab that has not been given a server yet.</summary>
    internal const string NoName = "new";

    private string _tabTitle = NoName;
    private string _shellTitle = string.Empty;
    private string _titleTaken = string.Empty;
    private string _announcedState = string.Empty;

    /// <summary>A connected terminal asks before closing; an ended or pending one does not.</summary>
    public string? CloseQuestion => IsConnected ? $"close {TabTitle}?" : null;

    public string TabTitle
    {
        get => _tabTitle;
        private set
        {
            if (Set(ref _tabTitle, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TabAutomationName)));
                PillTitleChanged();
            }
        }
    }

    public string PillTitle =>
        _shellTitle.Length == 0 ? TabTitle : TabTitles.WithShellTitle(TabTitle, _titleUser, _titleHost, _shellTitle);

    public string? PillTip
    {
        get
        {
            if (_shellTitle.Length == 0)
            {
                return null;
            }

            string host = _titlePort == 22 ? _titleHost : Session.DisplayHost(_titleHost, _titlePort);
            return $"{TabTitle} · {_titleUser}@{host}\n{_shellTitle}";
        }
    }

    public string TabAddress
    {
        get
        {
            if (IsLocal || _titleHost.Length == 0)
            {
                return _titleHost;
            }

            // TargetOf leaves out port 22: a remote desktop's usual port stays out the same way.
            string address = SavedSession.TargetOf(_titleUser, _titleHost, IsRdp && _titlePort == 3389 ? 22 : _titlePort).TrimStart('@');
            return IsRdp ? $"{address} · rdp" : address;
        }
    }

    private void PillTitleChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillTip)));
    }

    public string BadgeText
    {
        get => _badgeText;
        private set => Set(ref _badgeText, value);
    }

    public Brush BadgeBrush
    {
        get => _badgeBrush;
        private set => Set(ref _badgeBrush, value);
    }

    public bool HasBadge
    {
        get => _hasBadge;
        private set => Set(ref _hasBadge, value);
    }

    public string PillLook => IsActive ? "on" : IsShown ? "shown" : "off";

    /// <summary>New normal-screen output arrived while this tab was not on the screen.</summary>
    public bool HasActivity
    {
        get => _hasActivity;
        private set
        {
            if (Set(ref _hasActivity, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
            }
        }
    }

    /// <summary>The mark is for a connected SSH tab; RDP and every other state show their word.</summary>
    public bool ShowsActivityMark => IsConnected && _rdpView is null;

    /// <summary>A bell rang while this tab was not on the screen; looking at the tab clears it.</summary>
    public bool HasBell
    {
        get => _hasBell;
        private set
        {
            if (Set(ref _hasBell, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
            }
        }
    }

    public bool ShowsBellMark => ShowsActivityMark && HasBell && !IsShown && !ShowsAsksMark && !ServerSilent;

    /// <summary>The tab's server has not answered for a while: the activity mark is a Warn "?" until it does (PLAN.md 7).</summary>
    public bool ServerSilent
    {
        get => _serverSilent;
        private set
        {
            if (Set(ref _serverSilent, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
            }
        }
    }

    /// <summary>A question waits: a Warn "!" covers the other marks, and there is no badge (PLAN.md 7).</summary>
    public bool ShowsAsksMark => _stateWord == "asks";

    public bool ShowsFailedMark => false;
    public string ColourName => IsOneOff ? string.Empty : _colourName;
    public System.Windows.Media.Brush? ColourBrush => SessionColours.BrushFor(ColourName);
    public bool HasColour => ColourName.Length > 0;

    /// <summary>The sessions file or a folder's colour changed: take the colour of the read the caller made.</summary>
    public void RefreshColour(SavedSessionLoadResult current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (_linkedSession is not { Name.Length: > 0 } linked)
        {
            return;
        }

        SavedSession? fresh = current.Sessions.FirstOrDefault(session => string.Equals(session.Name, linked.Name, StringComparison.OrdinalIgnoreCase));

        // A session renamed or deleted meanwhile keeps the tab's link, coloured as the read in hand says, not as this
        // tab's older one.
        string freshColour = fresh is not null
            ? fresh.Colour.Length > 0
                ? fresh.Colour
                : current.FolderColours.TryGetValue(fresh.Folder, out string? folderColour) ? folderColour : string.Empty
            : linked.Colour.Length > 0
                ? linked.Colour
                : current.FolderColours.TryGetValue(linked.Folder.Trim(), out string? linkedFolderColour) ? linkedFolderColour : string.Empty;
        SetLinkedSession(fresh ?? linked, freshColour);
        if (fresh is { Protocol: SessionProtocol.Ssh })
        {
            FollowTerminalColours(fresh.TerminalColours);
        }
    }

    /// <summary>The activity mark is hidden while the bell mark takes its 10 px slot.</summary>
    public bool ShowsActivityMarkNow => ShowsActivityMark && !ShowsBellMark && !ShowsAsksMark;

    /// <summary>The area a bell's flash covers: the terminal's own surface.</summary>
    internal FrameworkElement BellArea => TerminalHost;

    /// <summary>
    /// This tab's question state (PLAN.md 7): "" when none, "question open"
    /// when its question is on the card, "question waiting" when another
    /// question is on screen first.
    /// </summary>
    public string PillQuestion
    {
        get => _pillQuestion;
        set
        {
            if (Set(ref _pillQuestion, value))
            {
                ShowsQuestionMark = value == "question waiting";
            }
        }
    }

    public bool ShowsQuestionMark
    {
        get => _showsQuestionMark;
        private set => Set(ref _showsQuestionMark, value);
    }

    /// <summary>The pill's UI Automation status (PLAN.md 7): on/shown/off, a state word, then the mark.</summary>
    public string PillStatus
    {
        get
        {
            string status = PillLook;
            if (_stateWord.Length > 0)
            {
                status += $" · {_stateWord}";
            }

            if (ServerSilent)
            {
                status += " · no answer";
            }
            else if (!IsShown && HasBell)
            {
                status += " · bell";
            }
            else if (!IsShown && HasActivity)
            {
                status += " · new output";
            }

            return status;
        }
    }

    public string TabAutomationName => $"{TabTitle} tab";

    /// <summary>
    /// The parts of the tab's title once it connects. The name is the saved session's, empty for a target typed into
    /// the form.
    /// </summary>
    private void SetTitleParts(string user, string host, int port)
    {
        _titleUser = user;
        _titleHost = host;
        _titlePort = port;
        _titleName = _linkedSession?.Name ?? string.Empty;
        RefreshTitle();
    }

    /// <summary>The title in the settings' tab title mode (PLAN.md 5) and its colour; a tab that never connected stays "new".</summary>
    private void RefreshTitle()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColourName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColourBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasColour)));
        if (_titleHost.Length > 0)
        {
            // A local tab is its program's name in every title mode (PLAN.md 3.15).
            TabTitle = IsLocal
                ? _titleHost
                : TabTitles.For(AppSettings.Current.TabTitle, _titleUser, _titleHost, IsOneOff ? string.Empty : _titleName);
        }

        ShowShellTitle();
        PillTitleChanged(); // the user@host it leaves out may be another
    }

    /// <summary>A connecting tab's badge, from the thread that asks; one whose connect has ended meanwhile keeps what that said.</summary>
    internal void SetBadgeOnUi(string text, Brush brush)
    {
        if (IsClosed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            SetBadge(text, brush);
            return;
        }

        try
        {
            Dispatcher.Invoke(() =>
            {
                if (!IsClosed && IsConnecting)
                {
                    SetBadge(text, brush);
                }
            });
        }
        catch (TaskCanceledException)
        {
            // The window is closing.
        }
    }

    /// <summary>
    /// The session's reader thread says normal-screen output arrived in a tab
    /// that was not being watched. Only the first chunk after the tab was left
    /// reaches here, and it queues one UI item (PLAN.md 6 "Output path").
    /// </summary>
    private void OnActivityArrived()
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

            // Raised just before the tab became active: it is seen now, and
            // stays seen (no further events) while it is watched.
            if (IsShown)
            {
                _bridge.MarkActivitySeen();
            }
            else
            {
                HasActivity = true;
            }
        });
    }

    /// <summary>
    /// The bridge says the title changed, on the reader thread or at a reset. It says so once until
    /// <see cref="NextTitle"/> listens again, so titles queue one UI item at a time however many come (PLAN.md 6
    /// "Output path").
    /// </summary>
    private void OnTitleArrived()
    {
        if (IsClosed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!_titleTimer.IsEnabled)
            {
                TakeTitle();
            }
        });
    }

    /// <summary>
    /// Shows the current title; the next one no sooner than the timer. When not wanted, nothing listens until Settings
    /// ask for it.
    /// </summary>
    private void TakeTitle()
    {
        if (IsClosed || AppSettings.Current.TabTitle != TabTitleMode.NameShellTitle)
        {
            _titleTimer.Stop();
            return;
        }

        _titleTaken = _bridge.Modes.Title;
        ShowShellTitle();
        _titleTimer.Start();
    }

    private void NextTitle()
    {
        if (_bridge.Modes.Title == _titleTaken)
        {
            _titleTimer.Stop();
            _bridge.ListenForTitle();
            if (_bridge.Modes.Title == _titleTaken) // one that came just before raised nothing
            {
                return;
            }
        }

        TakeTitle();
    }

    /// <summary>The shell's title on the pill: only while an SSH shell is connected, never a local program's.</summary>
    private void ShowShellTitle()
    {
        bool wanted = AppSettings.Current.TabTitle == TabTitleMode.NameShellTitle && ShowsActivityMark && !IsLocal;
        string title = wanted ? TabTitles.Clean(_bridge.Modes.Title) : string.Empty;
        if (title != _shellTitle)
        {
            _shellTitle = title;
            PillTitleChanged();
        }
    }

    /// <summary>
    /// Called on the session's reader thread: a chunk carried a bell. The setting's actions and the mark run on the UI
    /// thread (PLAN.md 6 "Output path").
    /// </summary>
    private void OnBellRang()
    {
        if (IsClosed)
        {
            return;
        }

        // The reader thread queues at most one bell item per tab until it has run: a flood of chunks rings thousands of
        // times a second, and the flash and tone are throttled anyway.
        if (Interlocked.Exchange(ref _bellPending, 1) == 1)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            Interlocked.Exchange(ref _bellPending, 0);
            if (IsClosed)
            {
                return;
            }

            if (!IsShown)
            {
                HasBell = true;
            }

            if ((Window.GetWindow(this) ?? OwnerWindow) is { } window)
            {
                BellSignal.Ring(window, this, IsShown);
            }
        });
    }

    /// <summary>
    /// Clears the news on the tab. A tab on the screen marks its output as seen, so a flood there raises nothing; in
    /// any other tab the next normal-screen output lights the mark.
    /// </summary>
    private void ResetActivity()
    {
        HasActivity = false;
        HasBell = false;
        if (IsShown)
        {
            _bridge.MarkActivitySeen();
        }
        else
        {
            _bridge.ClearActivity();
        }
    }

    /// <summary>The mark, and the shell's title, follow connecting, disconnecting and the RDP surface.</summary>
    private void RefreshActivityMark()
    {
        ShowShellTitle();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
    }

    internal void SetBadge(string text, Brush brush)
    {
        BadgeText = text;
        BadgeBrush = brush;
        _stateWord = text is "asks" or "retrying" or "closed" or "failed" ? text : string.Empty;
        HasBadge = !ShowsAsksMark; // asking is the "!" mark, not a word
        if (_stateWord == "asks" && Window.GetWindow(this) is { } window)
        {
            BellSignal.Attention(window); // it may be behind (PLAN.md 7.2)
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
        RaiseMarks();
        AnnounceState(_stateWord);
    }

    private void ClearBadge()
    {
        BadgeText = string.Empty;
        HasBadge = false;
        _stateWord = string.Empty;
        _announcedState = string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PillStatus)));
        RaiseMarks();
    }

    private void RaiseMarks()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsAsksMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsBellMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsActivityMarkNow)));
    }

    /// <summary>A state transition is announced once; never per output chunk.</summary>
    private void AnnounceState(string word)
    {
        if (word == _announcedState || word is not ("asks" or "failed" or "closed" or "retrying"))
        {
            return;
        }

        _announcedState = word;
        AutomationPeer? peer = UIElementAutomationPeer.FromElement(StatusText) ?? UIElementAutomationPeer.CreatePeerForElement(StatusText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
