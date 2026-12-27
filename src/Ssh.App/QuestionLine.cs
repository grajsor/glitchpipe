namespace Ssh.App;

/// <summary>Who caused a question: the user's own action, or the app on its own.</summary>
public enum QuestionSource
{
    /// <summary>A close, a paste or another action the user just took: opens at once.</summary>
    User,

    /// <summary>A notice or a network key: waits at the back.</summary>
    App,
}

/// <summary>One of a question's extra buttons, between its action and Cancel.</summary>
/// <param name="Answers">False: the question stays on screen after it.</param>
public sealed record QuestionChoice(string Label, Action Run, bool Answers = true);

/// <summary>One question the app wants answered, and what its answer runs.</summary>
public sealed class Question
{
    /// <summary>The question itself, e.g. <c>close db-2?</c>.</summary>
    public required string Text { get; init; }

    /// <summary>The action button's word: <c>Close</c>, <c>Paste</c>, <c>OK</c>.</summary>
    public required string Action { get; init; }

    /// <summary>Extra buttons under the text, before Cancel; empty for most questions.</summary>
    public IReadOnlyList<QuestionChoice> More { get; init; } = [];

    /// <summary>The buttons stand under the text also without extra ones.</summary>
    public bool ButtonsBelow { get; init; }

    /// <summary>What is chosen between: a row each under the text, its cells in columns; empty for most questions.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = [];

    /// <summary>A quiet line under the rows.</summary>
    public string Note { get; init; } = string.Empty;

    /// <summary>False for a notice: one action and no Cancel.</summary>
    public bool ShowCancel { get; init; } = true;

    /// <summary>The action, not Cancel, is the default: closing a connected tab (PLAN.md 7).</summary>
    public bool ActionIsDefault { get; init; }

    /// <summary>A press anywhere but the card and its own pill, or another program in front, cancels it (PLAN.md 7).</summary>
    public bool CancelOnClickAway { get; init; }

    /// <summary>The tab (a SessionView) it is about; null for the window's own.</summary>
    public object? Tab { get; init; }

    /// <summary>Whether the user or the app caused it; decides where it joins the line.</summary>
    public QuestionSource Source { get; init; }

    /// <summary>Runs when the action is taken; null for a notice.</summary>
    public Action? OnYes { get; init; }

    /// <summary>Runs when Cancel or Escape answers it; null for a notice.</summary>
    public Action? OnCancel { get; init; }

    /// <summary>Runs once, the first time the card shows this question.</summary>
    public Action? OnShown { get; init; }

    /// <summary>True once the card has shown it.</summary>
    public bool WasShown { get; set; }

    /// <summary>A notice that only says something: its one button is OK, and that runs nothing.</summary>
    public bool OnlySays => !ShowCancel && Action == "OK";

    /// <summary>
    /// Shows even while a modal dialog has the window disabled: the question a
    /// user's action inside that dialog caused (the reconnect question).
    /// </summary>
    public bool AllowOverModal { get; init; }

    /// <summary>The app's own question, but shown also while a drawer, card or sheet has the keyboard: the window came forward for it.</summary>
    public bool AllowOverOverlay { get; init; }
}

/// <summary>
/// The questions in order (spec "One at a time"): <see cref="Current"/> is on
/// screen; <see cref="Waiting"/> is what follows it. The user's questions go
/// in front, the app's at the back, and the same tab and text is asked once.
/// </summary>
public sealed class QuestionLine
{
    private readonly List<Question> _waiting = [];

    /// <summary>The question on screen, or null when there is none.</summary>
    public Question? Current { get; private set; }

    /// <summary>The questions after it, in the order they will open.</summary>
    public IReadOnlyList<Question> Waiting => _waiting;

    /// <summary>After every change of <see cref="Current"/> or <see cref="Waiting"/>.</summary>
    public event Action? Changed;

    /// <summary>
    /// Joins the line. A user's question opens at once and pushes the one on
    /// screen back to the front; an app's question waits at the back. False
    /// when the same tab and text is already asked or waiting. One that the
    /// user asks again gives way to the new one, on screen or not: what its
    /// button does may have changed since (the text of a paste).
    /// </summary>
    public bool Add(Question question)
    {
        Question? older = Same(Current, question) ? Current : _waiting.Find(waiting => Same(waiting, question));
        if (older is not null)
        {
            if (question.Source != QuestionSource.User)
            {
                return false;
            }

            _waiting.Remove(older);
        }

        if (Current is null || ReferenceEquals(Current, older))
        {
            Current = question;
        }
        else if (question.Source == QuestionSource.User)
        {
            _waiting.Insert(0, Current);
            Current = question;
        }
        else
        {
            _waiting.Add(question);
        }

        Changed?.Invoke();
        older?.OnCancel?.Invoke(); // nobody waits for its answer for ever
        return true;
    }

    /// <summary>Removes <see cref="Current"/> and opens the first waiting one; returns what was on screen.</summary>
    public Question? Finish()
    {
        Question? finished = Current;
        if (finished is null)
        {
            return null;
        }

        Current = _waiting.Count > 0 ? _waiting[0] : null;
        if (_waiting.Count > 0)
        {
            _waiting.RemoveAt(0);
        }

        Changed?.Invoke();
        return finished;
    }

    /// <summary>Removes a current or waiting question; runs no callback. True when it was there.</summary>
    public bool Remove(Question question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (ReferenceEquals(Current, question))
        {
            Current = _waiting.Count > 0 ? _waiting[0] : null;
            if (_waiting.Count > 0)
            {
                _waiting.RemoveAt(0);
            }

            Changed?.Invoke();
            return true;
        }

        int index = _waiting.IndexOf(question);
        if (index < 0)
        {
            return false;
        }

        _waiting.RemoveAt(index);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Removes the current and waiting questions about <paramref name="tab"/>,
    /// in order. Runs no callback: the caller cancels each returned question.
    /// </summary>
    public IReadOnlyList<Question> RemoveTab(object tab)
    {
        var removed = new List<Question>();
        bool currentGoes = Current is not null && ReferenceEquals(Current.Tab, tab);
        if (currentGoes)
        {
            removed.Add(Current!);
        }

        // The waiting ones go before the next is chosen, so a second question
        // of the same tab never takes the screen.
        for (int index = 0; index < _waiting.Count;)
        {
            if (ReferenceEquals(_waiting[index].Tab, tab))
            {
                removed.Add(_waiting[index]);
                _waiting.RemoveAt(index);
            }
            else
            {
                index++;
            }
        }

        if (currentGoes)
        {
            Current = _waiting.Count > 0 ? _waiting[0] : null;
            if (_waiting.Count > 0)
            {
                _waiting.RemoveAt(0);
            }
        }

        if (removed.Count > 0)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    private static bool Same(Question? asked, Question question) =>
        asked is not null &&
        ReferenceEquals(asked.Tab, question.Tab) &&
        asked.Text == question.Text;
}
