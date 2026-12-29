namespace Ssh.App;

/// <summary>Who caused a question.</summary>
public enum QuestionSource
{
    /// <summary>A close, a paste or another action the user just took, so it opens at once.</summary>
    User,

    /// <summary>A notice or a network key that the app raises on its own, so it waits at the back.</summary>
    App,
}

/// <summary>An extra button, before Cancel.</summary>
/// <param name="Answers">False keeps the question on screen.</param>
public sealed record QuestionChoice(string Label, Action Run, bool Answers = true);

public sealed class Question
{
    /// <summary>E.g. <c>close db-2?</c>.</summary>
    public required string Text { get; init; }

    /// <summary>The action button's word: <c>Close</c>, <c>Paste</c>, <c>OK</c>.</summary>
    public required string Action { get; init; }

    /// <summary>Extra buttons under the text, before Cancel; empty for most questions.</summary>
    public IReadOnlyList<QuestionChoice> More { get; init; } = [];

    /// <summary>Puts the buttons under the text also without extra ones.</summary>
    public bool ButtonsBelow { get; init; }

    /// <summary>The choices under the text, one row each, with cells in columns.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = [];

    /// <summary>A quiet line under the rows.</summary>
    public string Note { get; init; } = string.Empty;

    /// <summary>False for a notice: its action is the default, and it does not ask for attention.</summary>
    public bool ShowCancel { get; init; } = true;

    /// <summary>The word on a notice's second button, which does what Escape does. Null when the action only closes it.</summary>
    public string? No { get; init; }

    /// <summary>Makes the action the default, not Cancel, as when closing a connected tab, a window or the app (PLAN.md 7).</summary>
    public bool ActionIsDefault { get; init; }

    /// <summary>A press outside the card and its pill, or another program coming to the front, cancels it (PLAN.md 7).</summary>
    public bool CancelOnClickAway { get; init; }

    /// <summary>The SessionView it is about; null for the window's own.</summary>
    public object? Tab { get; init; }

    public QuestionSource Source { get; init; }

    /// <summary>Runs when the action is taken; null for a notice.</summary>
    public Action? OnYes { get; init; }

    /// <summary>Runs when Cancel or Escape answers it; null for a notice.</summary>
    public Action? OnCancel { get; init; }

    /// <summary>Runs once, the first time the card shows this question.</summary>
    public Action? OnShown { get; init; }

    public bool WasShown { get; set; }

    /// <summary>A notice whose only button is OK, which runs nothing.</summary>
    public bool OnlySays => !ShowCancel && Action == "OK";

    /// <summary>
    /// Shows also while a modal dialog has disabled the window, for the reconnect question that an action in that
    /// dialog causes.
    /// </summary>
    public bool AllowOverModal { get; init; }

    /// <summary>Shows the app's question also while a drawer, card or sheet has the keyboard, as the window came forward for it.</summary>
    public bool AllowOverOverlay { get; init; }
}

/// <summary>
/// The questions in order. The user's go in front and the app's at the back, and the same text for the same tab is
/// asked once.
/// </summary>
public sealed class QuestionLine
{
    private readonly List<Question> _waiting = [];

    public Question? Current { get; private set; }

    public IReadOnlyList<Question> Waiting => _waiting;

    public event Action? Changed;

    /// <summary>
    /// Joins the line. A user's question opens at once and pushes the one on screen back to the front; an app's
    /// question waits at the back. False when the same tab and text is already asked or waiting, unless the user asks:
    /// then the new one replaces the old, on screen or not, since what its button does may have changed (the text of a
    /// paste).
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

    /// <summary>Removes <see cref="Current"/>, opens the first waiting one and returns what was on screen.</summary>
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
    /// Removes the questions about <paramref name="tab"/>. It runs no callback, so the caller cancels each returned
    /// question.
    /// </summary>
    public IReadOnlyList<Question> RemoveTab(object tab)
    {
        var removed = new List<Question>();
        bool currentGoes = Current is not null && ReferenceEquals(Current.Tab, tab);
        if (currentGoes)
        {
            removed.Add(Current!);
        }

        // The waiting ones go before the next is chosen, so a second question of the same tab never takes the screen.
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
