using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

// The question card: what it asks, its place, its keyboard, its answers, and what cancels it.
public partial class MainWindow
{
    private Question? _shownQuestion;
    private IInputElement? _focusBeforeAsk;
    private long _confirmShownAt;
    private const int TypedOnMs = 1000;
    private const int TypingPauseMs = 500;
    private const int TypedOnMostMs = 3000;

    private bool _questionPlacementQueued;

    /// <summary>True while a placement runs: the layout it forces must not ask for another.</summary>
    private bool _placingQuestionCard;

    /// <summary>Unchanged offsets do not make WPF follow a moved window: the card needs a nudge.</summary>
    private bool _questionCardMoved;

    /// <summary>
    /// One placement per layout burst: resizes, moves and scrolls come many times, and each placement runs
    /// <c>UpdateLayout</c>. <c>Loaded</c> runs before render, so it lands in the same frame.
    /// </summary>
    private void RequestQuestionCardPlacement(bool moved = false)
    {
        // A move is remembered even while a placement is queued, or the Relative popup would keep its screen place.
        _questionCardMoved |= moved;

        // A placement raises size and scroll events itself. Asking from inside one would loop and hold the UI thread
        // above Input.
        if (!QuestionPopup.IsOpen || _questionPlacementQueued || _placingQuestionCard)
        {
            return;
        }

        _questionPlacementQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _questionPlacementQueued = false;
            bool nudge = _questionCardMoved;
            _questionCardMoved = false;
            PlaceQuestionCard(nudge);
        });
    }

    /// <summary>
    /// Asks in the card under <paramref name="near"/>'s pill, or at the window's right. Only the action button runs
    /// <paramref name="onYes"/>; Cancel (the default, and Escape) drops it. A user's question opens at once; the one on
    /// screen waits, not replaced.
    /// </summary>
    public bool Ask(string question, string yes, Action onYes, Action? onCancel = null, IAppTab? near = null, QuestionSource source = QuestionSource.User) =>
        Enqueue(new Question
        {
            Text = question,
            Action = yes,
            OnYes = onYes,
            OnCancel = onCancel,
            Tab = near,
            Source = source,
        });

    /// <summary>False when the same tab and text are already asked, or the window has closed.</summary>
    public bool Ask(Question question) => Enqueue(question);

    /// <summary>
    /// The next question opens, and no callback runs. With <paramref name="keepsKeyboard"/>, a user who has gone on in
    /// the tab stays there, and only a keyboard still in the card goes back.
    /// </summary>
    public void RemoveQuestion(Question question, bool keepsKeyboard = false)
    {
        bool onScreen = QuestionPopup.IsOpen && ReferenceEquals(_shownQuestion, question) &&
            !(keepsKeyboard && QuestionPopup.Child is { IsKeyboardFocusWithin: false });
        _questions.Remove(question);
        if (onScreen)
        {
            RestoreAskFocus(Keyboard.FocusedElement);
        }
    }

    /// <summary>A notice has one action, and OK beside one that does more than close it. Escape closes it too.</summary>
    public void AskNotice(string question, string action, Action onAction, IAppTab? near = null, Action? onShown = null) =>
        Enqueue(new Question
        {
            Text = question,
            Action = action,
            ShowCancel = false,
            No = action == "OK" ? null : "OK",
            OnYes = onAction,
            Tab = near,
            Source = QuestionSource.App,
            OnShown = onShown,
        });

    /// <summary>Says that <paramref name="what"/> failed by a fault of the app's own (PLAN.md, When the app fails).</summary>
    internal void ShowFault(string what, string? report, IAppTab? near = null) =>
        AskNotice(
            $"{what} did not work, because of {Faults.Words(report)}",
            report is null ? "OK" : "Open Folder",
            () =>
            {
                if (report is not null)
                {
                    ExplorerOpener.SelectFile(report);
                }
            },
            near: near);

    /// <summary>Remembers the keyboard when the line was empty, to give it back after the last answer.</summary>
    private bool Enqueue(Question question)
    {
        if (!AppWindows.All.Contains(this))
        {
            return false; // closed: a save that was still running found a conflict, and its card would belong to no window
        }

        if (_questions.Current is null || !QuestionPopup.IsOpen)
        {
            _focusBeforeAsk = Keyboard.FocusedElement;
        }

        if (question.Source == QuestionSource.User && AppWindows.AnotherInFront(this))
        {
            BringForward(); // the user's own doing: Exit in another window, or a close from the taskbar, minimised too
        }

        if (!_questions.Add(question))
        {
            ShowCurrentQuestion(); // it may have lost its window
            return false;
        }

        if (question.ShowCancel)
        {
            BellSignal.Attention(this); // it needs an answer, and this window may be behind (PLAN.md 7.2)
        }

        return true;
    }

    /// <summary>
    /// Shows the current question under its pill or at the window's right, or closes the card. Runs on every change of
    /// the line and after a window or strip move.
    /// </summary>
    private void ShowCurrentQuestion()
    {
        LeaveFullScreen();
        UpdatePillQuestions();
        Question? current = _questions.Current;
        if (current is null)
        {
            CloseQuestionCard();
            return;
        }

        if (WindowState == WindowState.Minimized || QuestionBlocked(current))
        {
            _shownQuestion = current;
            QuestionPopup.IsOpen = false;
            return;
        }

        if (QuestionPopup.IsOpen && PopupHandle() == IntPtr.Zero)
        {
            QuestionPopup.IsOpen = false; // the Popup does not notice its window is gone
        }

        bool fresh = !ReferenceEquals(_shownQuestion, current) || !QuestionPopup.IsOpen;
        if (!fresh)
        {
            PlaceQuestionCard(nudge: false);
            return;
        }

        _shownQuestion = current;
        ConfirmText.Text = current.Text;
        AutomationProperties.SetHelpText(ConfirmText, current.Text);
        ShowQuestionTable(current);
        ConfirmYesButton.Content = current.Action;
        ConfirmCancelButton.Content = current.No ?? "Cancel";
        ConfirmCancelButton.Visibility = current.ShowCancel || current.No is not null ? Visibility.Visible : Visibility.Collapsed;
        ConfirmYesButton.IsDefault = !current.ShowCancel || current.ActionIsDefault;
        ConfirmCancelButton.IsDefault = current.ShowCancel && !current.ActionIsDefault;
        MoreRow.Children.Clear();
        QuestionRow.Children.Clear();
        QuestionRow.Children.Add(ConfirmText);
        if (current.More.Count == 0 && !current.ButtonsBelow)
        {
            // The buttons stand beside the text.
            ConfirmYesButton.Margin = new Thickness(8, 0, 0, 0);
            ConfirmCancelButton.Margin = new Thickness(8, 0, 0, 0);
            QuestionRow.Children.Add(ConfirmYesButton);
            QuestionRow.Children.Add(ConfirmCancelButton);
            MoreRow.Visibility = Visibility.Collapsed;
        }
        else
        {
            // All the buttons share one row under the text, left-aligned.
            ConfirmYesButton.Margin = new Thickness(0);
            ConfirmCancelButton.Margin = new Thickness(8, 0, 0, 0);
            MoreRow.Children.Add(ConfirmYesButton);
            for (int i = 0; i < current.More.Count; i++)
            {
                QuestionChoice choice = current.More[i];
                var button = new Button
                {
                    Content = choice.Label,
                    Style = (Style)FindResource("Button.Small"),
                    Margin = new Thickness(8, 0, 0, 0),
                    Tag = choice,
                };
                AutomationProperties.SetAutomationId(button, $"ConfirmMore{i + 1}");
                button.Click += ConfirmMore_Click;
                MoreRow.Children.Add(button);
            }

            MoreRow.Children.Add(ConfirmCancelButton);
            MoreRow.Visibility = Visibility.Visible;
        }

        QuestionPopup.IsOpen = true;
        TraceFocus("queue", PopupHandle());
        BringQuestionCardToTop(); // at once: WPF opens a popup above every app
        _confirmShownAt = Environment.TickCount64;
        PlaceQuestionCard(nudge: false);
        // Take the keyboard now: a queued step can be starved while the UI thread answers UI Automation. Only while
        // this app is in front. Focusing the popup at startup, before the window's activation, left the app in the
        // background (Focus_returns_after_a_question_or_a_notice), and a question must not bring it forward over
        // another app. The queued step is the second try.
        IntPtr main = new WindowInteropHelper(this).Handle;
        IntPtr popup = PopupHandle();
        IntPtr foreground = GetForegroundWindow();
        if (foreground == main || foreground == popup)
        {
            TakeQuestionFocus(current, "question-open");
        }
        else
        {
            TraceFocus("question-open", popup, "skipped=not-foreground");
        }
        long queuedAt = Environment.TickCount64;
        bool ran = false;
        DispatcherTimer? stillQueued = null;
        if (FocusTracePath is not null)
        {
            // Trace only: after 1 s, above the focus step's priority, says the step is still queued.
            var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1000) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!ran)
                {
                    TraceFocus("still-queued", PopupHandle(), string.Create(
                        CultureInfo.InvariantCulture,
                        $"after={Environment.TickCount64 - queuedAt}"));
                }
            };
            timer.Start();
            stillQueued = timer;
        }

        try
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                ran = true;
                stillQueued?.Stop();
                // This line shows that the queued step ran at all.
                TraceFocus("question-callback", PopupHandle(), string.Create(
                    CultureInfo.InvariantCulture,
                    $"waited={Environment.TickCount64 - queuedAt}"));
                // Second try only: a late run must not take the keyboard from a later question, or from where the user
                // went.
                if (ReferenceEquals(_shownQuestion, current) && QuestionPopup.IsOpen)
                {
                    BringQuestionCardToTop();
                    if (!ReferenceEquals(_cardKeyboardFor, current) || GetFocus() != PopupHandle() || QuestionPopup.Child is not { IsKeyboardFocusWithin: true })
                    {
                        TakeQuestionFocus(current, "question"); // else a Tab pressed meanwhile would be undone, and Enter answer another button
                    }
                }

                // A tooltip closing now raises its window and the main one above the card.
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    if (QuestionPopup.IsOpen)
                    {
                        BringQuestionCardToTop();
                    }
                });

                AutomationPeer? peer = UIElementAutomationPeer.FromElement(ConfirmText) ?? UIElementAutomationPeer.CreatePeerForElement(ConfirmText);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            });
        }
        catch (InvalidOperationException)
        {
            // The dispatcher is shutting down; nothing can take the keyboard then.
        }

        if (!current.WasShown)
        {
            current.WasShown = true;
            current.OnShown?.Invoke();
        }
    }

    /// <summary>A screen reader reads the rows and note with the text.</summary>
    private void ShowQuestionTable(Question question)
    {
        QuestionTable.Children.Clear();
        QuestionTable.Visibility = question.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (question.Rows.Count == 0)
        {
            ConfirmText.ClearValue(AutomationProperties.NameProperty);
            return;
        }

        AutomationProperties.SetName(ConfirmText, string.Join("\n", [question.Text, .. question.Rows.Select(row => string.Join(", ", row.Where(cell => cell.Length > 0))), question.Note]));
        var table = new Grid { Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        int columns = question.Rows.Max(row => row.Count);
        for (int column = 0; column < columns; column++)
        {
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        for (int row = 0; row < question.Rows.Count; row++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int column = 0; column < question.Rows[row].Count; column++)
            {
                var cell = new TextBlock
                {
                    Text = question.Rows[row][column],
                    Foreground = (Brush)FindResource(column == 0 ? "Fg" : "Dim"),
                    Margin = new Thickness(0, 2, column < columns - 1 ? 24 : 0, 2),
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                table.Children.Add(cell);
            }
        }

        QuestionTable.Children.Add(table);
        QuestionTable.Children.Add(new TextBlock
        {
            Text = question.Note,
            Style = (Style)FindResource("FieldNote"),
            Margin = new Thickness(0, 8, 0, 0),
        });
    }

    /// <summary>
    /// Marks each pill: <c>question open</c> for the card's question, <c>question waiting</c> for one further down the
    /// line.
    /// </summary>
    private void UpdatePillQuestions()
    {
        Question? current = _questions.Current;
        foreach (TabInfo info in TabInfos)
        {
            string state = current is not null && ReferenceEquals(current.Tab, info.View)
                ? "question open"
                : _questions.Waiting.Any(waiting => ReferenceEquals(waiting.Tab, info.View))
                    ? "question waiting"
                    : string.Empty;
            info.View.PillQuestion = state;
        }
    }

    /// <summary>
    /// True while the card may not show the question: a modal dialog has disabled the window, or an app question would
    /// take the keyboard from an overlay being typed in.
    /// </summary>
    private bool QuestionBlocked(Question question) =>
        (!IsEnabled && !question.AllowOverModal) ||
        (question.Source == QuestionSource.App && !question.AllowOverOverlay && !question.WasShown && AnyOverlayHasKeyboard());

    private bool AnyOverlayHasKeyboard() =>
        _drawer.HasKeyboard ||
        _forwardsCard?.HasKeyboard == true ||
        _commandList?.HasKeyboard == true ||
        _updateCard?.HasKeyboard == true ||
        _importSheet?.HasKeyboard == true ||
        _exportSheet?.HasKeyboard == true;

    /// <summary>
    /// WPF opens a popup topmost, so a question asked with another app in front would lie over that app. Keeps the card
    /// above this app only.
    /// </summary>
    private void BringQuestionCardToTop()
    {
        if (PresentationSource.FromVisual(ConfirmText) is HwndSource source && source.Handle != IntPtr.Zero)
        {
            Overlay.PlaceAboveApp(source.Handle, new WindowInteropHelper(this).Handle);
        }
    }

    /// <summary>The card's own keys: Escape and the app's chords work while it has the keyboard.</summary>
    private void QuestionCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TypedOn(e) || (e.IsRepeat && (e.Key is Key.Enter or Key.Space || e.SystemKey == Key.F4)))
        {
            // Held since before the question (even the Alt+F4 that asked it) or typed on into it: only a new press
            // answers.
            e.Handled = true;
            return;
        }

        HandleFormKey(e);
    }

    private void GuardCard()
    {
        _cardGuarded = _questions.Current?.Source == QuestionSource.App;
        _cardKeyboardAt = Environment.TickCount64;
        _cardKeyAt = 0;
        _cardMoved = false;
    }

    /// <summary>The key belongs to what was being typed when the app's question came. Never Escape (Cancel) or an app chord.</summary>
    private bool TypedOn(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key; // with Alt
        if (!_cardGuarded || key == Key.Escape ||
            ((Keyboard.Modifiers & ~ModifierKeys.Shift) != 0 && key is not (Key.Enter or Key.Space)))
        {
            return false;
        }

        long now = Environment.TickCount64;
        bool answers = key is Key.Enter or Key.Space;
        bool moves = key is Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down;
        if ((_cardFollows && moves) || (now - _cardKeyboardAt >= TypedOnMs && now - _cardKeyAt >= TypingPauseMs))
        {
            if (_cardMoved && answers)
            {
                // Meant for the button that Tab would have gone to, not for the one that has the keyboard.
                _cardMoved = false;
                _cardKeyAt = now;
                return true;
            }

            _cardGuarded = false;
            return false;
        }

        if (answers && !_cardMoved && now - _cardKeyboardAt >= TypedOnMostMs)
        {
            return false; // pressed again and again: for the button the card opened on, never for one a Tab went to
        }

        _cardMoved |= moves;
        _cardKeyAt = now;
        return true;
    }

    /// <summary>
    /// Notes when the card's window loses the front to another window or program (not to this one), and when it gets it
    /// back.
    /// </summary>
    private IntPtr QuestionPopupMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0006 /* WM_ACTIVATE */)
        {
            if (((long)wParam & 0xFFFF) != 0)
            {
                _cardWaits = false;
                GuardCard();
            }
            else if (QuestionPopup.IsOpen && !AppWindows.IsOf(this, lParam))
            {
                _cardWaits = true;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 4 DIP below the header, left-aligned with the asking pill (scrolled into view), inside the window. Without a
    /// tab, 10 DIP from the right edge.
    /// </summary>
    private void PlaceQuestionCard(bool nudge)
    {
        Question? current = _questions.Current;
        if (!QuestionPopup.IsOpen || current is null || QuestionPopup.Child is not FrameworkElement card)
        {
            return;
        }

        _placingQuestionCard = true;
        try
        {
            PlaceQuestionCardCore(current, card, nudge);
        }
        finally
        {
            _placingQuestionCard = false;
        }
    }

    private void PlaceQuestionCardCore(Question current, FrameworkElement card, bool nudge)
    {
        card.UpdateLayout();
        double windowWidth = Root.ActualWidth;
        double maximum = windowWidth - 10 - card.ActualWidth;
        double left;
        double top = Root.RowDefinitions[0].ActualHeight;
        if (current.Tab is IAppTab view && PillOf(view) is { } pill)
        {
            // Scroll only a pill that is out of view: a scroll places the card again, and the arrows must still work.
            if (ScrollerOf(pill) is { } scroller)
            {
                double at = pill.TranslatePoint(new Point(0, 0), scroller).X;
                if (at < -0.5 || at + pill.ActualWidth > scroller.ViewportWidth + 0.5)
                {
                    pill.BringIntoView();
                    scroller.UpdateLayout();
                }
            }

            left = pill.TranslatePoint(new Point(0, 0), Root).X;

            // Under its pill in whichever strip it is: a lower group's strip is
            // below the title bar, and the card must not hang at the top.
            top = Math.Max(top, pill.TranslatePoint(new Point(0, pill.ActualHeight), Root).Y);
        }
        else
        {
            left = maximum;
        }

        double placed = Math.Clamp(left, 10, Math.Max(10, maximum));
        bool unchanged = Math.Abs(QuestionPopup.HorizontalOffset - placed) < 0.5;
        QuestionPopup.HorizontalOffset = placed;
        QuestionPopup.VerticalOffset = top + 4;

        // A Relative popup keeps its screen place when the window moves, so nudge it. Only a move needs this. Compare
        // the clamped place, so a card pushed in from the right follows too.
        if (nudge && unchanged)
        {
            QuestionPopup.HorizontalOffset = placed + 0.5;
            QuestionPopup.HorizontalOffset = placed;
        }
    }

    /// <summary>
    /// A popup is a window of its own, so take Win32 focus first. <paramref name="label"/> in the trace:
    /// <c>question-open</c>, or <c>question</c> for the second try.
    /// </summary>
    private void TakeQuestionFocus(Question question, string label)
    {
        IntPtr popup = PopupHandle();
        _cardWaits = AppWindows.AnotherInFront(this);
        if (_cardWaits)
        {
            TraceFocus(label, popup, "skipped=another-window"); // it takes it when this window comes forward
            return;
        }

        if (PresentationSource.FromVisual(ConfirmText) is HwndSource card)
        {
            card.RemoveHook(QuestionPopupMessage);
            card.AddHook(QuestionPopupMessage);
        }

        if (!ReferenceEquals(_cardKeyboardFor, question))
        {
            _cardKeyboardFor = question;
            _cardFollows = question.Tab is FileView && _cardAnswered is { } answered && Environment.TickCount64 - _cardAnsweredAt < TypedOnMs &&
                ReferenceEquals(answered.Tab, question.Tab) && answered.Action == question.Action;
            GuardCard();
        }

        string setFocus = "setfocus=none";
        if (popup != IntPtr.Zero)
        {
            IntPtr previous = SetFocus(popup);
            int error = Marshal.GetLastWin32Error();
            // SetFocus returns the window that had the focus, so NULL may be a success; only an error is a failure.
            setFocus = previous != IntPtr.Zero || error == 0 ? "setfocus=ok" : $"setfocus=failed err={error}";
        }

        if (!question.ShowCancel || question.ActionIsDefault)
        {
            _ = ConfirmYesButton.Focus();
        }
        else
        {
            _ = ConfirmCancelButton.Focus();
        }

        _cardWaits = AppWindows.InFront() is null; // another program is in front: may need it again
        TraceFocus(label, popup, setFocus);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => TraceFocus("question-idle", popup));
    }

    /// <summary>True while the question card is up, so the terminal must not take the keyboard.</summary>
    public bool QuestionCardOpen => QuestionPopup.IsOpen;

    /// <summary>Zero while the popup has no window yet.</summary>
    private IntPtr PopupHandle() =>
        PresentationSource.FromVisual(ConfirmText) is HwndSource source ? source.Handle : IntPtr.Zero;

    /// <summary>
    /// Says where the keyboard is, so a question without it shows who has it. Only with <c>SSH_KEY_TRACE</c> set; a
    /// trace that cannot be written never breaks the app.
    /// </summary>
    private void TraceFocus(string label, IntPtr popup, string? setFocus = null)
    {
        if (FocusTracePath is null)
        {
            return;
        }

        IntPtr main = new WindowInteropHelper(this).Handle;
        AppendKeyTrace(FocusTracePath, string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} focus {label} {(setFocus is null ? string.Empty : setFocus + " ")}" +
            $"focus=0x{GetFocus():X} input=0x{GetQueueStatus(QsInput):X} " +
            $"active=0x{GetActiveWindow():X} foreground=0x{GetForegroundWindow():X} " +
            $"popup=0x{popup:X} main=0x{main:X} cancel={ConfirmCancelButton.IsKeyboardFocused}"));
    }

    /// <summary>Gives Win32 focus back to the window, so that <see cref="RestoreAskFocus"/> can work.</summary>
    private void CloseQuestionCard()
    {
        if (_shownQuestion is null && !QuestionPopup.IsOpen)
        {
            return;
        }

        _shownQuestion = null;
        _cardKeyboardFor = null;
        _cardWaits = false;
        QuestionPopup.IsOpen = false;
        ConfirmYesButton.IsDefault = false;
        ConfirmCancelButton.IsDefault = false;
        ConfirmCancelButton.Visibility = Visibility.Visible;
        if (!AppWindows.AnotherInFront(this) &&
            PresentationSource.FromVisual(this) is HwndSource source && source.Handle != IntPtr.Zero)
        {
            _ = SetFocus(source.Handle);
        }
    }

    private void ConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        Question? answered = _questions.Current;
        if (answered is null)
        {
            return;
        }

        _cardAnswered = answered;
        _cardAnsweredAt = Environment.TickCount64;
        _questions.Finish();
        IInputElement? before = Keyboard.FocusedElement;
        answered.OnYes?.Invoke();

        RestoreAskFocus(before);
    }

    private void ConfirmMore_Click(object sender, RoutedEventArgs e)
    {
        Question? answered = _questions.Current;
        if (answered is null || sender is not Button { Tag: QuestionChoice choice })
        {
            return;
        }

        if (!choice.Answers)
        {
            choice.Run();
            return;
        }

        _cardAnswered = answered;
        _cardAnsweredAt = Environment.TickCount64;
        _questions.Finish();
        IInputElement? before = Keyboard.FocusedElement;
        choice.Run();

        RestoreAskFocus(before);
    }

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e)
    {
        Question? answered = _questions.Current;
        if (answered is null)
        {
            return;
        }

        _cardAnswered = null; // nothing follows a Cancel
        _questions.Finish();
        IInputElement? before = Keyboard.FocusedElement;
        answered.OnCancel?.Invoke();

        RestoreAskFocus(before);
    }

    /// <summary>
    /// A focus the action moved within this window stays; else the old one returns. Never takes it from the next
    /// question.
    /// </summary>
    private void RestoreAskFocus(IInputElement? before)
    {
        if (_questions.Current is not null && QuestionPopup.IsOpen)
        {
            return;
        }

        IInputElement? after = Keyboard.FocusedElement;
        if (!ReferenceEquals(after, before) &&
            after is DependencyObject node &&
            ReferenceEquals(Window.GetWindow(node), this))
        {
            return;
        }

        // A question moved from another window remembers that window's focus; this window's dialogs count as it. Nobody
        // types on the window itself or on a remote desktop's surface, and a pill has the keyboard only for its menu.
        if (_focusBeforeAsk is UIElement { IsVisible: true, IsEnabled: true } element and not Window and not RdpView && ReferenceEquals(MainWindowOf(element), this) &&
            AutomationProperties.GetAutomationId(element) != "TabPill" &&
            !InAnotherTab(element)) // the action went to another tab
        {
            _ = element.Focus();
            return;
        }

        _active?.RefreshFocus();
    }

    /// <summary>True when the element is in a tab without the keyboard.</summary>
    internal bool InAnotherTab(DependencyObject element) =>
        Tabs.Any(tab => !ReferenceEquals(tab, _active) && IsInsideElement(element, tab.Element));

    /// <summary>The app window an element belongs to: its own window, or the one owning its dialog.</summary>
    private static MainWindow? MainWindowOf(DependencyObject element)
    {
        Window? window = Window.GetWindow(element);
        while (window is not null and not MainWindow)
        {
            window = window.Owner;
        }

        return window as MainWindow;
    }

    /// <summary>
    /// For the double-click time after a question appears the card ignores the mouse, so a fast second click on the ×
    /// answers nothing. Never blocks the keyboard.
    /// </summary>
    private bool ConfirmGuarded =>
        QuestionPopup.IsOpen &&
        Environment.TickCount64 - _confirmShownAt < GetDoubleClickTime();

    /// <summary>
    /// A press in any app window, terminal included, cancels a cancel-on-click-away question (PLAN.md 7). Not on the
    /// card or its pill (a drag takes the card along), nor within the double-click time.
    /// </summary>
    private void CancelOnPressElsewhere(ref MSG msg, ref bool handled)
    {
        // WM_LBUTTONDOWN, RBUTTONDOWN, MBUTTONDOWN, XBUTTONDOWN and their non-client forms.
        bool client = msg.message is 0x0201 or 0x0204 or 0x0207 or 0x020B;
        if (!(client || msg.message is 0x00A1 or 0x00A4 or 0x00A7 or 0x00AB) ||
            _questions.Current is not { CancelOnClickAway: true } question || !QuestionPopup.IsOpen || ConfirmGuarded)
        {
            return;
        }

        IntPtr popup = PopupHandle();
        if (popup != IntPtr.Zero && (msg.hwnd == popup || IsChild(popup, msg.hwnd)))
        {
            return;
        }

        // The press's own point (a posted press has one too), in screen pixels.
        long packed = (long)msg.lParam;
        var at = new NativePoint { X = (short)(packed & 0xFFFF), Y = (short)((packed >> 16) & 0xFFFF) };
        if (client)
        {
            _ = ClientToScreen(msg.hwnd, ref at);
        }

        if (question.Tab is IAppTab view && PillOf(view) is { IsVisible: true } pill &&
            PresentationSource.FromVisual(pill) is not null)
        {
            Point inPill = pill.PointFromScreen(new Point(at.X, at.Y));
            if (inPill.X >= 0 && inPill.Y >= 0 && inPill.X < pill.ActualWidth && inPill.Y < pill.ActualHeight)
            {
                return;
            }
        }

        ConfirmCancel_Click(this, new RoutedEventArgs());
    }

    private void CancelOnAppDeactivated(object? sender, EventArgs e)
    {
        if (_questions.Current is { CancelOnClickAway: true } && QuestionPopup.IsOpen)
        {
            ConfirmCancel_Click(this, new RoutedEventArgs());
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    private void QuestionCard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ConfirmGuarded)
        {
            e.Handled = true;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    /// <summary>winuser.h <c>QS_INPUT</c> (Windows 8 and later): <c>QS_MOUSE | QS_KEY | QS_RAWINPUT | QS_TOUCH | QS_POINTER</c>.</summary>
    private const uint QsInput = 0x1C07;

    [DllImport("user32.dll")]
    private static extern uint GetQueueStatus(uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
