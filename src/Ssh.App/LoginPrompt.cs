using System.Globalization;
using System.Text;

namespace Ssh.App;

/// <summary>
/// A question printed in the terminal and answered there. The connect thread
/// calls <see cref="Ask"/> and waits; the UI thread hands over the keys typed
/// while no session is attached with <see cref="Feed"/>. Echoed questions show
/// the typed text, hidden ones never do.
/// </summary>
public sealed class LoginPrompt
{
    private readonly Action<string> _show;
    private readonly object _gate = new();
    private readonly StringBuilder _line = new();
    private TaskCompletionSource<string?>? _completion;
    private bool _asking;
    private bool _hidden;
    private bool _tokenCancelled;
    private string? _answer;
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
    /// it is answered, cancelled or <paramref name="cancel"/> is signalled.
    /// </summary>
    /// <returns>The answer, or <see langword="null"/> when cancelled.</returns>
    public string? Ask(string question, bool hidden, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(question);

        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        lock (_gate)
        {
            if (_asking)
            {
                throw new InvalidOperationException("a login question is already open");
            }

            _asking = true;
            _hidden = hidden;
            _tokenCancelled = false;
            _answer = null;
            _line.Clear();
            _completion = completion;
            if (hidden)
            {
                _ = Interlocked.Increment(ref _hiddenOpen);
            }

            if (cancel.CanBeCanceled)
            {
                registration = cancel.Register(static state => ((LoginPrompt)state!).CancelFromToken(), this);
            }

            _show(question);
        }

        try
        {
            string? answer = completion.Task.GetAwaiter().GetResult();
            lock (_gate)
            {
                if (_tokenCancelled)
                {
                    _show("\r\n");
                }
            }

            return answer;
        }
        finally
        {
            registration.Dispose();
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

    private void CancelFromToken()
    {
        lock (_gate)
        {
            if (!_asking)
            {
                return;
            }

            _tokenCancelled = true;
            _answer = null;
            Finish();
        }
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

        _ = _completion!.TrySetResult(_answer);
    }
}
