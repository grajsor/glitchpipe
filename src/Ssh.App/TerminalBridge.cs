using System.Text;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>Which mouse events a program asked for (DECSET 9/1000/1002/1003).</summary>
public enum MouseTracking
{
    None,
    X10,
    Normal,
    ButtonEvent,
    AnyEvent,
}

/// <summary>
/// The terminal modes this app must act on itself because the native control
/// does not: mouse reporting (and its SGR encoding) and bracketed paste. Fed
/// with the same output the control renders; only <c>CSI ? Pm h/l</c> and
/// <c>ESC c</c> matter, everything else passes through.
/// </summary>
public sealed class VtModes
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _parameters = new();
    private int _state; // 0 ground, 1 after ESC, 2 in CSI
    private bool _private;

    public MouseTracking Mouse { get; private set; }

    public bool SgrMouse { get; private set; }

    public bool BracketedPaste { get; private set; }

    public void Feed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            foreach (char c in text)
            {
                Step(c);
            }
        }
    }

    private void Step(char c)
    {
        switch (_state)
        {
            case 0:
                if (c == '\u001b')
                {
                    _state = 1;
                }

                break;

            case 1:
                if (c == '[')
                {
                    _state = 2;
                    _private = false;
                    _parameters.Clear();
                }
                else
                {
                    if (c == 'c')
                    {
                        // RIS: a full reset turns every mode off.
                        Mouse = MouseTracking.None;
                        SgrMouse = false;
                        BracketedPaste = false;
                    }

                    _state = c == '\u001b' ? 1 : 0;
                }

                break;

            default:
                if (c == '?' && _parameters.Length == 0 && !_private)
                {
                    _private = true;
                }
                else if (char.IsAsciiDigit(c) || c == ';')
                {
                    _parameters.Append(c);
                }
                else if (c >= '@' && c <= '~')
                {
                    if (_private && (c == 'h' || c == 'l'))
                    {
                        foreach (string mode in _parameters.ToString().Split(';', StringSplitOptions.RemoveEmptyEntries))
                        {
                            Apply(mode, c == 'h');
                        }
                    }

                    _state = 0;
                }
                else if (c == '\u001b')
                {
                    _state = 1;
                }
                else if (c < ' ' || c > '/')
                {
                    // Not a CSI after all (or a control char inside it): drop it.
                    _state = 0;
                }

                break;
        }
    }

    private void Apply(string mode, bool on)
    {

        switch (mode)
        {
            case "9":
                SetMouse(MouseTracking.X10, on);
                break;
            case "1000":
                SetMouse(MouseTracking.Normal, on);
                break;
            case "1002":
                SetMouse(MouseTracking.ButtonEvent, on);
                break;
            case "1003":
                SetMouse(MouseTracking.AnyEvent, on);
                break;
            case "1006":
                SgrMouse = on;
                break;
            case "2004":
                BracketedPaste = on;
                break;
        }
    }

    private void SetMouse(MouseTracking tracking, bool on)
    {
        if (on)
        {
            Mouse = tracking;
        }
        else if (Mouse == tracking)
        {
            Mouse = MouseTracking.None;
        }
    }
}

/// <summary>The xterm mouse report for one event, in the encoding the program chose.</summary>
public static class MouseReport
{
    public const int Left = 0;
    public const int Middle = 1;
    public const int Right = 2;
    public const int WheelUp = 64;
    public const int WheelDown = 65;

    /// <summary>
    /// Encodes one event at a zero-based cell. <paramref name="button"/> is the
    /// button pressed or released (or -1 for motion with no button); returns
    /// null when the encoding cannot represent it (legacy encoding past
    /// column/row 223).
    /// </summary>
    public static string? Encode(int button, bool release, bool motion, int column, int row, bool alt, bool control, bool sgr)
    {
        int code = button < 0 ? 3 : button;
        if (motion)
        {
            code += 32;
        }

        if (alt)
        {
            code += 8;
        }

        if (control)
        {
            code += 16;
        }

        int x = column + 1;
        int y = row + 1;
        if (sgr)
        {
            return $"\u001b[<{code};{x};{y}{(release ? 'm' : 'M')}";
        }

        if (release)
        {
            // The legacy encoding cannot say which button was released.
            code = (code & ~3) | 3;
        }

        if (x > 223 || y > 223)
        {
            return null;
        }

        return $"\u001b[M{(char)(32 + code)}{(char)(32 + x)}{(char)(32 + y)}";
    }
}

/// <summary>
/// Joins the native terminal control to a <see cref="Session"/>: output is
/// decoded and handed to the control on the session's reader thread (the
/// control parses it synchronously, which is the backpressure), and the
/// control's input goes to the session.
/// </summary>
public sealed class TerminalBridge : ITerminalConnection
{
    private readonly Decoder _decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetDecoder();
    private readonly Lock _gate = new();

    public event EventHandler<TerminalOutputEventArgs>? TerminalOutput;

    /// <summary>The control's grid changed: columns, rows.</summary>
    public event Action<uint, uint>? Resized;

    public VtModes Modes { get; } = new();

    public Session? Session { get; set; }

    /// <summary>Bytes from the remote, on the session's reader thread.</summary>
    public void Output(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        string text;
        lock (_gate)
        {
            char[] chars = new char[data.Length + 4];
            int count = _decoder.GetChars(data, 0, data.Length, chars, 0);
            text = new string(chars, 0, count);
        }

        Show(text);
    }

    /// <summary>Text for the terminal that did not come from the remote.</summary>
    public void Show(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        Modes.Feed(text);
        TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(text));
    }

    /// <summary>Input for the remote (keys, paste, mouse reports).</summary>
    public void Send(string text)
    {
        if (text.Length > 0)
        {
            Session?.Write(Encoding.UTF8.GetBytes(text));
        }
    }

    void ITerminalConnection.Start()
    {
    }

    void ITerminalConnection.WriteInput(string data) => Send(data);

    void ITerminalConnection.Resize(uint rows, uint columns) => Resized?.Invoke(columns, rows);

    void ITerminalConnection.Close()
    {
    }
}
