using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
/// Tracks the terminal modes this app must act on itself, as the native control does not expose them: mouse reporting
/// (and its SGR encoding) and bracketed paste. It follows the Windows Terminal output parser's rules where they matter
/// (C0/C1, numeric parameters, intermediates, subparameters, control strings), so it cannot drift from the control and
/// send an unbracketed paste or the wrong mouse report.
/// </summary>
public sealed class VtModes
{
    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        CsiParam,
        CsiCursor,
        CsiSkip,
        CsiIntermediate,
        CsiIgnore,
        Osc,
        OscTermination,
        Dcs,
        SosPmApc,
    }

    /// <summary>The only characters that can end a CSI that sets no mode: final byte, ESC, CAN, SUB.</summary>
    private static readonly SearchValues<char> CsiSkipStops = SearchValues.Create(
        "@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~\u001b\u0018\u001a");

    private readonly Lock _gate = new();
    private readonly StringBuilder _parameters = new();
    private State _state = State.Ground;
    private bool _private;
    private bool _intermediate;
    private bool _subParameter;
    private int _cursorValue;
    private bool _cursorSpace;

    /// <summary>The mouse mode that is on: one at a time, as in the control.</summary>
    public MouseTracking Mouse { get; private set; }

    public bool SgrMouse { get; private set; }

    public bool BracketedPaste { get; private set; }

    /// <summary>Keys go out as Windows key records (9001), as a Windows server's shell asks: a shell that did not ask cannot read them.</summary>
    public bool Win32Keys { get; private set; }

    /// <summary>On the alternate screen (1049; the control has no 47 and 1047).</summary>
    public bool AlternateScreen { get; private set; }

    /// <summary>A CSI with more parameter characters is ignored whole.</summary>
    public const int MaxParameterLength = 1024;

    /// <summary>A longer sequence is cancelled, as the control keeps it all until its end.</summary>
    public const int MaxSequenceLength = 16 * 1024 * 1024;

    private int _sequenceLength;

    /// <summary>The rest of a longer title is dropped as it comes.</summary>
    public const int MaxTitleLength = 200;

    private readonly StringBuilder _oscText = new();
    private int _oscCode;
    private bool _inOscText;
    private volatile string _title = string.Empty;
    private string _titleBeforeAlternate = string.Empty;

    /// <summary>
    /// The window title a program set last (OSC 0 or 2), as sent but without control characters: it is the server's
    /// text, so <see cref="TabTitles.Clean"/> comes before any use. Leaving the alternate screen brings back the title
    /// from before it: a shell that sends none would keep the title of the vim that ended.
    /// </summary>
    public string Title => _title;

    /// <summary>Called when another connection's output follows, as the title was the old one's.</summary>
    public void ForgetTitle()
    {
        lock (_gate)
        {
            _title = string.Empty;
            _titleBeforeAlternate = string.Empty;
        }
    }

    /// <summary>The sequence open now is longer than <see cref="MaxSequenceLength"/>.</summary>
    public bool Endless => _sequenceLength > MaxSequenceLength;

    /// <summary>The parameter buffer's current length; for tests and diagnostics.</summary>
    public int ParameterLength => _parameters.Length;

    /// <summary>
    /// Whether the last feed printed on the normal screen, even if it then switched screens.
    /// <see cref="ResetPrintedOnNormalScreen"/> starts the check for a chunk.
    /// </summary>
    public bool PrintedOnNormalScreen { get; private set; }

    public void ResetPrintedOnNormalScreen() => PrintedOnNormalScreen = false;

    /// <summary>
    /// Whether the last feed saw a bell: a BEL in the ground state. One that ends an OSC or sits inside a DCS, SOS, PM
    /// or APC string does not count. <see cref="ResetRang"/> starts the check for a chunk.
    /// </summary>
    public bool Rang { get; private set; }

    public void ResetRang() => Rang = false;

    /// <summary>
    /// A program reset the cursor (DECSCUSR 0, or <c>ESC c</c>, which makes it blink) since
    /// <see cref="ClearCursorToDefault"/>: the settings' cursor is still to be shown.
    /// </summary>
    public bool CursorToDefault { get; private set; }

    /// <summary>The last cursor style shown (DECSCUSR 1 to 6); 0 is the terminal's default.</summary>
    public int CursorStyle { get; private set; }

    /// <summary>Between sequences: text the app adds here cannot split one.</summary>
    public bool InGround => _state == State.Ground;

    /// <summary>The settings' cursor was shown: the reset is answered.</summary>
    public void ClearCursorToDefault() => CursorToDefault = false;

    public void Feed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            ReadOnlySpan<char> rest = text;
            int open = rest.Length; // how much of the text belongs to the sequence open at its end
            while (!rest.IsEmpty)
            {
                // In Ground only ESC changes state (C0, C1 and printable text do not), so plain text is skipped with a
                // vectorised search.
                if (_state == State.Ground)
                {
                    int escape = rest.IndexOf('\u001b');
                    ReadOnlySpan<char> plain = escape < 0 ? rest : rest[..escape];
                    if (plain.Contains('\a'))
                    {
                        Rang = true;
                    }

                    if (!AlternateScreen && PrintsSomething(plain))
                    {
                        PrintedOnNormalScreen = true;
                    }

                    _sequenceLength = 0;
                    if (escape < 0)
                    {
                        return;
                    }

                    rest = rest[escape..];
                    open = rest.Length;
                }

                // A CSI that cannot change a mode is skipped to its final byte, unbuffered: colour sequences never
                // touch the parameter buffer, and a hostile digit run cannot grow it.
                if (_state == State.CsiSkip)
                {
                    int stop = rest.IndexOfAny(CsiSkipStops);
                    if (stop < 0)
                    {
                        break;
                    }

                    rest = rest[stop..];
                }

                Step(rest[0]);
                rest = rest[1..];
            }

            _sequenceLength = _state == State.Ground ? 0 : _sequenceLength + open;
        }
    }

    private static bool PrintsSomething(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (c >= ' ' && c != '\u007f' && (c < '\u0080' || c > '\u009f'))
            {
                return true;
            }
        }

        return false;
    }

    private void Step(char c)
    {
        // The output parser ignores C1 controls; only the input parser takes them.
        if (c >= '\u0080' && c <= '\u009f')
        {
            return;
        }

        // CAN and SUB cancel a sequence. Other C0 controls and DEL leave the state alone, except that BEL ends an OSC.
        if (c != '\u001b' && (c < ' ' || c == '\u007f'))
        {
            if (c is '\u0018' or '\u001a')
            {
                _state = State.Ground;
            }
            else if (c == '\a')
            {
                if (_state == State.Ground)
                {
                    Rang = true;
                }
                else if (_state == State.Osc)
                {
                    EndOsc();
                }
            }

            return;
        }

        switch (_state)
        {
            case State.Ground:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }

                break;

            case State.Escape:
                Escape(c);
                break;

            case State.EscapeIntermediate:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }
                else if (c > '/')
                {
                    // Digits end it too: ESC ( 0, the line-drawing characters.
                    _state = State.Ground;
                }

                break;

            case State.CsiEntry:
            case State.CsiParam:
                Csi(c);
                break;

            case State.CsiCursor:
                CsiCursor(c);
                break;

            case State.CsiSkip:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }
                else if (c >= '@' && c <= '~')
                {
                    _state = State.Ground;
                }

                break;

            case State.CsiIntermediate:
            case State.CsiIgnore:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }
                else if (c >= '@' && c <= '~')
                {
                    _state = State.Ground;
                }

                break;

            case State.Osc:
                if (c == '\u001b')
                {
                    _state = State.OscTermination;
                }
                else
                {
                    Osc(c);
                }

                break;

            case State.OscTermination:
                if (c == '\\')
                {
                    EndOsc();
                }
                else
                {
                    // Windows Terminal terminates the OSC on ESC and feeds the
                    // next character to the escape parser.
                    _state = State.Escape;
                    Escape(c);
                }

                break;

            case State.Dcs:
            case State.SosPmApc:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }

                break;
        }
    }

    private void Escape(char c)
    {
        switch (c)
        {
            case '\u001b':
                _state = State.Escape;
                break;
            case '[':
                ResetCsi();
                _state = State.CsiEntry;
                break;
            case ']':
                _oscText.Clear();
                _oscCode = 0;
                _inOscText = false;
                _state = State.Osc;
                break;
            case 'P':
                _state = State.Dcs;
                break;
            case 'X' or '^' or '_':
                _state = State.SosPmApc;
                break;
            case 'c':
                // RIS: a full reset turns every mode off, the alternate screen too.
                Mouse = MouseTracking.None;
                SgrMouse = false;
                BracketedPaste = false;
                Win32Keys = false;
                SwitchScreen(alternate: false);
                CursorToDefault = true;
                CursorStyle = 0;
                _state = State.Ground;
                break;
            default:
                _state = c >= ' ' && c <= '/' ? State.EscapeIntermediate : State.Ground;
                break;
        }
    }

    /// <summary>One character of an OSC: its number, then the text, kept only for a title.</summary>
    private void Osc(char c)
    {
        if (_inOscText)
        {
            if (_oscCode is 0 or 2 && _oscText.Length < MaxTitleLength)
            {
                _oscText.Append(c);
            }
        }
        else if (c == ';')
        {
            _inOscText = true;
        }
        else if (char.IsAsciiDigit(c))
        {
            _oscCode = Math.Min((_oscCode * 10) + (c - '0'), 9999);
        }
    }

    /// <summary>Takes the title when the OSC set a new one.</summary>
    private void EndOsc()
    {
        _state = State.Ground;
        if (_inOscText && _oscCode is 0 or 2 && !_oscText.Equals(_title))
        {
            _title = _oscText.ToString();
        }
    }

    private void Csi(char c)
    {
        if (_state == State.CsiEntry)
        {
            if (c == '?')
            {
                // Only '?' can make this a DECSET/DECRST.
                _private = true;
                _state = State.CsiParam;
                return;
            }

            if (c == '\u001b')
            {
                _state = State.Escape;
                return;
            }

            if (c >= '@' && c <= '~')
            {
                // Such as ESC[H: it is already over and can set no mode.
                _state = State.Ground;
                return;
            }

            if (char.IsAsciiDigit(c) || c == ' ')
            {
                // DECSCUSR: ESC [ 0 q, or ESC [ q with no number.
                _cursorValue = char.IsAsciiDigit(c) ? c - '0' : 0;
                _cursorSpace = c == ' ';
                _state = State.CsiCursor;
                return;
            }

            // Without '?' no CSI can change a mode: skip to its final byte. Colour sequences never touch the parameter
            // buffer.
            _state = State.CsiSkip;
            return;
        }

        if (char.IsAsciiDigit(c))
        {
            if (!_subParameter && !AppendParameter(c))
            {
                _state = State.CsiSkip;
                return;
            }

            _state = State.CsiParam;
            return;
        }

        if (c == ';')
        {
            if (!_subParameter && !AppendParameter(c))
            {
                _state = State.CsiSkip;
                return;
            }

            _state = State.CsiParam;
            return;
        }

        if (c == ':')
        {
            _subParameter = true;
            _state = State.CsiParam;
            return;
        }

        if (c is '<' or '=' or '>' or '?')
        {
            // A parameter byte after the first position is not a DECSET/DECRST.
            _state = State.CsiSkip;
            return;
        }

        if (c >= ' ' && c <= '/')
        {
            _intermediate = true;
            _state = State.CsiSkip;
            return;
        }

        if (c == '\u001b')
        {
            _state = State.Escape;
            return;
        }

        if (c >= '@' && c <= '~')
        {
            ApplyParameters(c);
            _state = State.Ground;
            return;
        }

        // C0 controls and DEL do not end a CSI.
    }

    /// <summary>
    /// <c>ESC [ 0 q</c> resets to the default and 1–6 are styles; anything else is not a cursor change. A colour
    /// sequence leaves here at its first <c>;</c>.
    /// </summary>
    private void CsiCursor(char c)
    {
        if (char.IsAsciiDigit(c))
        {
            if (_cursorSpace)
            {
                _state = State.CsiSkip;
                return;
            }

            _cursorValue = Math.Min((_cursorValue * 10) + (c - '0'), 99);
            return;
        }

        if (c == ' ')
        {
            if (_cursorSpace)
            {
                _state = State.CsiSkip;
                return;
            }

            _cursorSpace = true;
            return;
        }

        if (c == 'q' && _cursorSpace)
        {
            if (_cursorValue <= 6)
            {
                CursorToDefault = _cursorValue == 0;
                CursorStyle = _cursorValue;
            }

            _state = State.Ground;
            return;
        }

        if (c == '\u001b')
        {
            _state = State.Escape;
            return;
        }

        if (c >= '@' && c <= '~')
        {
            _state = State.Ground;
            return;
        }

        _state = State.CsiSkip;
    }

    /// <summary>False when there is no room, and the sequence is then ignored whole.</summary>
    private bool AppendParameter(char c)
    {
        if (_parameters.Length >= MaxParameterLength)
        {
            return false;
        }

        _parameters.Append(c);
        return true;
    }

    private void ApplyParameters(char final)
    {
        if (!_private || _intermediate || _subParameter || final is not ('h' or 'l'))
        {
            return;
        }

        // Parse in place, as ToString and Split per sequence are measurable on colour-heavy output.
        bool on = final == 'h';
        long value = 0;
        bool any = false;
        bool overflow = false;
        for (int i = 0; i < _parameters.Length; i++)
        {
            char c = _parameters[i];
            if (c == ';')
            {
                if (any && !overflow)
                {
                    Apply((int)value, on);
                }

                value = 0;
                any = false;
                overflow = false;
                continue;
            }

            any = true;
            if (overflow)
            {
                continue;
            }

            int digit = c - '0';
            if (value > (int.MaxValue - digit) / 10)
            {
                overflow = true;
                continue;
            }

            value = (value * 10) + digit;
        }

        if (any && !overflow)
        {
            Apply((int)value, on);
        }
    }

    private void Apply(int mode, bool on)
    {
        switch (mode)
        {
            // As in the control, setting or resetting 1000, 1002 or 1003 ends the others. It knows no 9, so 9 off ends
            // only 9.
            case 9 when on || Mouse == MouseTracking.X10:
                Mouse = on ? MouseTracking.X10 : MouseTracking.None;
                break;
            case 1000:
                Mouse = on ? MouseTracking.Normal : MouseTracking.None;
                break;
            case 1002:
                Mouse = on ? MouseTracking.ButtonEvent : MouseTracking.None;
                break;
            case 1003:
                Mouse = on ? MouseTracking.AnyEvent : MouseTracking.None;
                break;
            case 1006:
                SgrMouse = on;
                break;
            case 2004:
                BracketedPaste = on;
                break;
            case 1049:
                SwitchScreen(on);
                break;
            case 9001:
                Win32Keys = on;
                break;
        }
    }

    private void SwitchScreen(bool alternate)
    {
        if (alternate == AlternateScreen)
        {
            return;
        }

        if (alternate)
        {
            _titleBeforeAlternate = _title;
        }
        else
        {
            _title = _titleBeforeAlternate;
        }

        AlternateScreen = alternate;
    }

    private void ResetCsi()
    {
        _parameters.Clear();
        _private = false;
        _intermediate = false;
        _subParameter = false;
    }
}

/// <summary>The xterm mouse report for one event.</summary>
public static class MouseReport
{
    public const int Left = 0;
    public const int Middle = 1;
    public const int Right = 2;
    public const int WheelUp = 64;
    public const int WheelDown = 65;

    /// <summary>
    /// Encodes one event at a zero-based cell. A <paramref name="button"/> of -1 means motion with no button. Null when
    /// the encoding cannot hold it (legacy past column or row 223).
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
/// Joins the native terminal control to a <see cref="Session"/>. Output goes to the control on the session's reader
/// thread, and as the control parses it synchronously, that is the backpressure.
/// </summary>
public sealed class TerminalBridge : ITerminalConnection
{
    /// <summary>
    /// For benchmarks: with <c>SSH_ECHO_TRACE</c> set to a file, the milliseconds from a single key to its parsed echo
    /// are appended there, one line per key.
    /// </summary>
    private static readonly string? EchoTracePath =
        Environment.GetEnvironmentVariable("SSH_ECHO_TRACE") is { Length: > 0 } path ? path : null;

    private readonly Decoder _decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetDecoder();
    private readonly Lock _gate = new();
    private readonly Lock _showGate = new();
    private bool _detached;
    private long _echoSent;
    private char _echoKey;
    private int _activity;
    private int _titleRaised;
    private volatile string? _settingsCursor;
    private volatile SessionLog? _log;
    private volatile bool _serverSetsClipboard = true;
    private volatile bool _watchShown;
    private volatile IShellInput? _shell;
    private readonly ClipboardGuard _clipboardGuard = new();

    /// <summary>
    /// How deep this thread is in <see cref="ShowCore"/> and <see cref="NotTyped"/>; what the control sends then is not
    /// user input.
    /// </summary>
    [ThreadStatic]
    private static int _showing;

    public event EventHandler<TerminalOutputEventArgs>? TerminalOutput;

    /// <summary>
    /// Normal-screen output, raised on the reader thread once until <see cref="ClearActivity"/>, so the UI is queued
    /// only once.
    /// </summary>
    public event Action? ActivityArrived;

    /// <summary>
    /// Raised when <see cref="VtModes.Title"/> changes, once until <see cref="ListenForTitle"/>, so a flood of titles
    /// costs the window one item. It comes on the reader thread, or on the window's at a <see cref="Reset"/>.
    /// </summary>
    public event Action? TitleArrived;

    /// <summary>
    /// Raised once when the control has parsed text, the app's own too, on the thread that gave it, until
    /// <see cref="WatchShown"/> is set again.
    /// </summary>
    public event Action? Shown;

    /// <summary>When set, the next text raises <see cref="Shown"/> (for the find bar).</summary>
    public bool WatchShown
    {
        get => _watchShown;
        set => _watchShown = value;
    }

    /// <summary>A bell came. Raised on the reader thread, never for the app's own text.</summary>
    public event Action? BellRang;

    /// <summary>An OSC 52 was cancelled (PLAN.md 6). Raised on the session's reader thread.</summary>
    public event Action? ClipboardBlocked;

    /// <summary>The control's grid changed: columns, rows.</summary>
    public event Action<uint, uint>? Resized;

    public VtModes Modes { get; } = new();

    /// <summary>
    /// The connection whose output this shows. A new one restarts the <see cref="ClipboardGuard"/>, so a half-blocked
    /// OSC 52 cannot swallow its first lines. Set it before reading that output, or the guard loses its place and an
    /// answer is dropped.
    /// </summary>
    public IShellInput? Shell
    {
        get => _shell;
        set
        {
            if (ReferenceEquals(_shell, value))
            {
                return;
            }

            lock (_showGate)
            {
                _shell = value;
                if (value is not null)
                {
                    _clipboardGuard.Reset(); // not at an end: the reader may still have output of the old one
                    Modes.ForgetTitle();
                }
            }

            // A connection that ended inside a multi-byte character leaves its bytes here; the next one starts clean.
            lock (_gate)
            {
                _decoder.Reset();
            }
        }
    }

    /// <summary>
    /// The DECSCUSR sequence of the cursor chosen in Settings, shown after a cursor reset; null shows nothing. Written
    /// on the UI thread, read on the reader thread.
    /// </summary>
    public string? SettingsCursor
    {
        get => _settingsCursor;
        set => _settingsCursor = value;
    }

    /// <summary>
    /// The tab's session log, if one runs: the remote's output only, never the
    /// app's own text. Written on the UI thread, read on the reader thread.
    /// </summary>
    public SessionLog? Log
    {
        get => _log;
        set
        {
            lock (_showGate)
            {
                // What came before the log opened goes first.
                if (value is not null && _logPending is { Length: > 0 } held)
                {
                    value.Write(held.ToString());
                    if (held.Length > LogPendingCap)
                    {
                        value.GiveUp(); // more came than is held: no log with a hole
                    }
                }

                _logPending = null;
                _log = value;
            }
        }
    }

    /// <summary>Output held until the wanted log opens, up to <see cref="LogPendingCap"/> characters.</summary>
    private StringBuilder? _logPending;

    private const int LogPendingCap = 2 * 1024 * 1024;

    /// <summary>
    /// A log is wanted for the session about to start: its first output (the banner, the message of the day, the first
    /// prompt) is kept until the log opens, which happens a moment later, off the window's thread.
    /// </summary>
    public void HoldForLog(bool wanted)
    {
        lock (_showGate)
        {
            // Reset at every start, so a failed start's text never reaches a later log.
            _logPending = wanted && _log is null ? new StringBuilder() : null;
        }
    }

    /// <summary>
    /// Settings' <c>serverSetsClipboard</c>, true by default. When false the output goes through the
    /// <see cref="ClipboardGuard"/>. Written on the UI thread, read on the reader thread; a change restarts the guard.
    /// </summary>
    public bool ServerSetsClipboard
    {
        get => _serverSetsClipboard;
        set
        {
            if (_serverSetsClipboard == value)
            {
                return;
            }

            lock (_showGate)
            {
                _serverSetsClipboard = value;
                _clipboardGuard.Reset();
            }
        }
    }

    /// <summary>
    /// Keys, pastes and text the app sends for the user, on the sending thread. Never the terminal's replies to
    /// programs, which it writes while output is shown.
    /// </summary>
    public event Action<string>? UserInput;

    /// <summary>Keys typed while there is no session (the reconnect prompt's <c>r</c>).</summary>
    public event Action<string>? InputWithoutSession;

    /// <summary>Bytes from the remote, on the session's reader thread; the span is borrowed.</summary>
    public void Output(ReadOnlySpan<byte> data)
    {
        // A log whose folder is behind holds the output up here, before the
        // locks that the window's thread takes too.
        _log?.WaitForRoom();

        string text;
        char[] chars = ArrayPool<char>.Shared.Rent(data.Length + 4);
        try
        {
            lock (_gate)
            {
                int count = _decoder.GetChars(data, chars, flush: false);
                text = new string(chars, 0, count);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }

        // The control stops reading at a NUL, which terminals ignore. Strip before the guard, so both see the same.
        if (text.Contains('\0'))
        {
            text = text.Replace("\0", string.Empty, StringComparison.Ordinal);
        }

        bool rang;
        bool blocked = false;
        lock (_showGate)
        {
            if (_detached)
            {
                return;
            }

            if (!ServerSetsClipboard)
            {
                text = _clipboardGuard.Filter(text, out blocked);
            }

            Modes.ResetPrintedOnNormalScreen();
            Modes.ResetRang();
            if (text.Length > 0)
            {
                ShowCore(text);
                if (_log is { } log)
                {
                    log.Write(text);
                }
                else if (_logPending is { } pending && pending.Length <= LogPendingCap)
                {
                    _ = pending.Append(text);
                }
            }

            // Only between sequences: a read that ends inside one waits for the read that ends it, unless the program
            // chooses its own cursor there.
            if (Modes.CursorToDefault && Modes.InGround && SettingsCursor is { } cursor)
            {
                ShowCore(cursor);
                Modes.ClearCursorToDefault();
            }

            rang = Modes.Rang;
            if (Modes.PrintedOnNormalScreen && Interlocked.Exchange(ref _activity, 1) == 0)
            {
                ActivityArrived?.Invoke();
            }
        }

        if (rang)
        {
            BellRang?.Invoke();
        }

        if (blocked)
        {
            ClipboardBlocked?.Invoke();
        }
    }

    /// <summary>Lets the next title change raise <see cref="TitleArrived"/> again.</summary>
    public void ListenForTitle() => Interlocked.Exchange(ref _titleRaised, 0);

    /// <summary>The tab was left: the next normal-screen output raises the event again.</summary>
    public void ClearActivity() => Interlocked.Exchange(ref _activity, 0);

    /// <summary>For the watched tab: nothing is raised, so there is no UI round-trip, until <see cref="ClearActivity"/>.</summary>
    public void MarkActivitySeen() => Interlocked.Exchange(ref _activity, 1);

    /// <summary>
    /// The tab this bridge belongs to is gone: no delivery reaches the terminal from now on. A delivery already inside
    /// the gate finishes before this returns.
    /// </summary>
    public void Detach()
    {
        lock (_showGate)
        {
            _detached = true;
        }
    }

    /// <summary>Shows text that did not come from the remote.</summary>
    public void Show(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        lock (_showGate)
        {
            if (_detached)
            {
                return;
            }

            ShowCore(text);
        }
    }

    /// <summary>
    /// Also empties the scrollback, and never lands inside an output chunk. The settings' cursor follows, as a reset
    /// makes the control's own blink.
    /// </summary>
    public void Reset()
    {
        lock (_showGate)
        {
            if (_detached)
            {
                return;
            }

            // ESC < first: in VT52 mode the rest would be text.
            ShowCore("\u001b<\u001bc\u001b[3J" + SettingsCursor);
        }
    }

    /// <summary>Undoes program colours: 0 to 255 (OSC 4), and text, background, cursor and selection (OSC 10, 11, 12, 17).</summary>
    internal const string OwnColours =
        "\u001b]104\u001b\\\u001b]110\u001b\\\u001b]111\u001b\\\u001b]112\u001b\\\u001b]117\u001b\\";

    /// <summary>
    /// Runs the control's SetTheme, ordered with the output. That drops the colours a program set and sets the
    /// settings' cursor; a program's cursor is shown again, but not inside a cut sequence.
    /// </summary>
    public void ChangeTheme(Action setTheme)
    {
        ArgumentNullException.ThrowIfNull(setTheme);
        lock (_showGate)
        {
            setTheme();
            string cursor = $"\u001b[{Modes.CursorStyle} q";
            if (!_detached && Modes.InGround && Modes.CursorStyle != 0 && cursor != SettingsCursor)
            {
                ShowCore(cursor);
            }
        }
    }

    private void ShowCore(string text)
    {
        string title = Modes.Title;
        Modes.Feed(text);
        if (Modes.Endless)
        {
            text += "\u0018"; // CAN: the control lets go of it
            Modes.Feed("\u0018");
        }

        _showing++;
        try
        {
            TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(text));
        }
        finally
        {
            _showing--;
        }

        // Here, not in Output: the app's own reset also leaves the alternate screen and changes the title.
        if (!string.Equals(title, Modes.Title, StringComparison.Ordinal) && Interlocked.Exchange(ref _titleRaised, 1) == 0)
        {
            TitleArrived?.Invoke();
        }

        // After the control has the text: a search that follows a set of WatchShown saw it, or this raises.
        if (_watchShown)
        {
            _watchShown = false;
            Shown?.Invoke();
        }

        if (EchoTracePath is not null)
        {
            TraceEcho(text);
        }
    }

    /// <summary>Input the app fills in on the user's behalf (a paste's text, the Tab key).</summary>
    public void SendUserText(string text)
    {
        Send(text);
        UserInput?.Invoke(text);
    }

    /// <summary>Runs what makes the control send something the user did not type (the wheel's arrow keys): it goes to this shell only.</summary>
    public static void NotTyped(Action act)
    {
        ArgumentNullException.ThrowIfNull(act);
        _showing++;
        try
        {
            act();
        }
        finally
        {
            _showing--;
        }
    }

    private void WriteInput(string data)
    {
        Send(data);
        if (_showing == 0 && data is not "\u001b[I" and not "\u001b[O")
        {
            UserInput?.Invoke(data);
        }
    }

    public void Send(string text)
    {
        if (text.Length > 0)
        {
            if (EchoTracePath is not null && text.Length == 1)
            {
                _echoKey = text[0];
                Volatile.Write(ref _echoSent, Stopwatch.GetTimestamp());
            }

            if (Shell is { } shell)
            {
                _ = shell.Write(Encoding.UTF8.GetBytes(text), takeOwnership: true);
            }
            else
            {
                InputWithoutSession?.Invoke(text);
            }
        }
    }

    /// <summary>
    /// A mouse report for the remote. Latin-1 is one byte a value, as xterm's
    /// legacy encoding expects: every mouse report value is at most 255, and
    /// an SGR report is ASCII. No session is not a prompt: send nothing.
    /// </summary>
    public void SendMouse(string report)
    {
        if (report.Length > 0 && Shell is { } shell)
        {
            _ = shell.Write(Encoding.Latin1.GetBytes(report), takeOwnership: true);
        }
    }

    private void TraceEcho(string text)
    {
        long sent = Volatile.Read(ref _echoSent);
        if (sent != 0 && text.Contains(_echoKey, StringComparison.Ordinal))
        {
            _echoSent = 0;
            double ms = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
            File.AppendAllText(EchoTracePath!, ms.ToString("0.000", CultureInfo.InvariantCulture) + "\n");
        }
    }

    void ITerminalConnection.Start()
    {
    }

    void ITerminalConnection.WriteInput(string data) => WriteInput(data);

    void ITerminalConnection.Resize(uint rows, uint columns) => Resized?.Invoke(columns, rows);

    void ITerminalConnection.Close()
    {
    }
}
