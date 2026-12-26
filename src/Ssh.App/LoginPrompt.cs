using System.Globalization;
using System.Text;

namespace Ssh.App;

/// <summary>
/// A question printed in the terminal and answered there. The connect thread
/// calls <see cref="Ask"/> and waits; the UI thread hands over the keys typed
/// while no session is attached with <see cref="Feed"/>. Echoed questions show
/// the typed text, hidden ones never do. What a server says during the login is
/// printed here too, so that it never comes between a question and who asks it.
/// </summary>
public sealed class LoginPrompt
{
    private readonly Action<string> _show;
    private readonly object _gate = new();
    private readonly StringBuilder _line = new();
    private TaskCompletionSource<string?>? _completion;
    private bool _asking;
    private bool _hidden;
    private string? _answer;
    private string? _named; // the login whose lines were printed last; null since a server said something
    private string _held = string.Empty; // what a server said while a question is open
    private static int _hiddenOpen;

    public LoginPrompt(Action<string> show)
    {
        ArgumentNullException.ThrowIfNull(show);
        _show = show;
    }

    /// <summary>
    /// How long a question waits for its answer, read once per process from
    /// <c>SSH_LOGIN_PROMPT_SECONDS</c> (the test seam); 120 s otherwise.
    /// </summary>
    public static int TimeoutSeconds { get; } = ReadTimeoutSeconds();

    private static int ReadTimeoutSeconds()
    {
        string? text = Environment.GetEnvironmentVariable("SSH_LOGIN_PROMPT_SECONDS");
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) && seconds > 0
            ? seconds
            : 120;
    }

    /// <summary>The number of hidden questions waiting, process-wide.</summary>
    public static int HiddenOpen => Volatile.Read(ref _hiddenOpen);

    /// <summary>Whether a question is waiting for an answer.</summary>
    public bool IsAsking
    {
        get
        {
            lock (_gate)
            {
                return _asking;
            }
        }
    }

    /// <summary>
    /// Prints <paramref name="question"/> and blocks the calling thread until
    /// it is answered, cancelled or <paramref name="cancel"/> is signalled. One
    /// that is still open ends as cancelled: the login went on without its answer.
    /// </summary>
    /// <param name="question">The question, printed as it is.</param>
    /// <param name="hidden">Whether what is typed is not shown.</param>
    /// <param name="cancel">Ends the question.</param>
    /// <param name="login">
    /// The lines that say whose login asks, one string for each login of a connect. They are printed right above the
    /// question, unless they were printed last for this login and no server has said anything since.
    /// </param>
    /// <param name="serversWords">The question itself is what a server says, with who asks in front of it.</param>
    /// <returns>The answer, or <see langword="null"/> when cancelled.</returns>
    public string? Ask(string question, bool hidden, CancellationToken cancel, string? login = null, bool serversWords = false)
    {
        ArgumentNullException.ThrowIfNull(question);

        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        lock (_gate)
        {
            EndOpen();
            _asking = true;
            _hidden = hidden;
            _answer = null;
            _line.Clear();
            _completion = completion;
            if (hidden)
            {
                _ = Interlocked.Increment(ref _hiddenOpen);
            }

            ShowFor(login, question);
            if (serversWords)
            {
                _named = null;
            }

            if (cancel.CanBeCanceled)
            {
                registration = cancel.Register(() =>
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_completion, completion))
                        {
                            EndOpen();
                        }
                    }
                });
            }
        }

        try
        {
            return completion.Task.GetAwaiter().GetResult();
        }
        finally
        {
            registration.Dispose();
        }
    }

    /// <summary>A line of the app's own about the login, below the <paramref name="login"/>'s lines as a question is.</summary>
    public void Say(string text, string? login = null)
    {
        lock (_gate)
        {
            EndOpen();
            ShowFor(login, text);
        }
    }

    /// <summary>The <paramref name="login"/>'s lines are there already: its user was typed in them.</summary>
    public void Named(string login)
    {
        lock (_gate)
        {
            _named = login;
        }
    }

    /// <summary>
    /// What a server said, cleaned already. While a question is open it waits for the
    /// answer: below the question it could pass for another one.
    /// </summary>
    public void ShowServerText(string text)
    {
        lock (_gate)
        {
            _held += text;
            if (!_asking)
            {
                ShowHeld();
            }
        }
    }

    /// <summary>The login is over: a question that is still open ends as cancelled.</summary>
    public void End()
    {
        lock (_gate)
        {
            EndOpen();
        }
    }

    private void ShowFor(string? login, string text)
    {
        if (login is not null && !ReferenceEquals(login, _named))
        {
            _named = login;
            text = login + text;
        }

        _show(text);
    }

    private void ShowHeld()
    {
        if (_held.Length > 0)
        {
            string held = _held;
            _held = string.Empty;
            _named = null;
            _show(held);
        }
    }

    private void EndOpen()
    {
        if (_asking)
        {
            _answer = null;
            _show("\r\n");
            Finish();
        }
    }

    /// <summary>
    /// Takes keys typed while no session is attached. Returns
    /// <see langword="false"/> when no question is open, and drops the keys.
    /// </summary>
    public bool Feed(string keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_gate)
        {
            if (!_asking)
            {
                return false;
            }

            if (keys == "\x1b")
            {
                Cancel();
                return true;
            }

            for (int i = 0; i < keys.Length; i++)
            {
                char key = keys[i];
                if (key == '\x1b')
                {
                    i = SkipEscape(keys, i);
                    continue;
                }

                if (key == '\x03')
                {
                    Cancel();
                    return true;
                }

                if (key is '\r' or '\n')
                {
                    Submit();
                    return true;
                }

                if (key is '\x7f' or '\b')
                {
                    Backspace();
                    continue;
                }

                if (key == '\x15')
                {
                    Clear();
                    continue;
                }

                if (char.IsControl(key))
                {
                    continue;
                }

                _ = _line.Append(key);
                if (!_hidden)
                {
                    _show(key.ToString());
                }
            }

            return true;
        }
    }

    private static int SkipEscape(string keys, int start)
    {
        int next = start + 1;
        if (next >= keys.Length)
        {
            return start;
        }

        if (keys[next] == '[')
        {
            for (int i = next + 1; i < keys.Length; i++)
            {
                if (keys[i] is >= '\x40' and <= '\x7e')
                {
                    return i;
                }
            }

            return keys.Length - 1;
        }

        return keys[next] == 'O'
            ? Math.Min(next + 1, keys.Length - 1)
            : start;
    }

    private void Submit()
    {
        _answer = _line.ToString();
        _show("\r\n");
        Finish();
    }

    private void Cancel()
    {
        _answer = null;
        _show("^C\r\n");
        Finish();
    }

    private void Backspace()
    {
        if (_line.Length == 0)
        {
            return;
        }

        _line.Length--;
        if (!_hidden)
        {
            _show("\b \b");
        }
    }

    private void Clear()
    {
        if (!_hidden)
        {
            for (int i = 0; i < _line.Length; i++)
            {
                _show("\b \b");
            }
        }

        _line.Clear();
    }

    private void Finish()
    {
        // The answer is handed over once; the editor keeps no copy of it.
        _line.Clear();
        _asking = false;
        if (_hidden)
        {
            _hidden = false;
            _ = Interlocked.Decrement(ref _hiddenOpen);
        }

        ShowHeld();
        (TaskCompletionSource<string?> asked, string? answer) = (_completion!, _answer);
        _completion = null;
        _answer = null;
        _ = asked.TrySetResult(answer);
    }
}
