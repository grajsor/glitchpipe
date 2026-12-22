using System.Buffers;
using System.Text;

namespace Ssh.App;

/// <summary>
/// Keeps a server from setting the clipboard (PLAN.md 6): it follows the
/// server's output the way the terminal control's parser does
/// (<see cref="VtModes"/>: CAN and SUB cancel, other C0 and DEL leave the
/// state alone, and C1 is ignored) and, at the <c>;</c> that makes a sequence
/// an OSC 52, puts CAN in its place. The control cancels the sequence itself,
/// and the rest of that OSC, up to its BEL, CAN, SUB or ST, is dropped. A
/// macro's definition (<c>DCS … ! z</c>) and call (<c>CSI … * z</c>) are
/// cancelled the same way, without the warning, because a macro could replay
/// an OSC 52 behind the guard. C1 controls (U+0080 to U+009F) are cut out and
/// change no state: the control ignores them unless a program turned them on,
/// which the guard cannot tell. Nothing is held back or rebuilt otherwise, so
/// every other character reaches the control as it came. One per terminal;
/// not thread-safe (the bridge calls it under its lock).
/// </summary>
public sealed class ClipboardGuard
{
    private enum State
    {
        Ground,
        Escape,
        OscParam,
        Blocked,
        BlockedEscape,
        DcsParam,
        CsiParam,
    }

    private const char Esc = '\u001b';
    private const char Can = '\u0018';
    private const char Sub = '\u001a';
    private const char Bel = '\a';

    /// <summary>An OSC number stops growing here: past it, it is no number the guard cares about.</summary>
    private const int MaxParameter = 100_000;

    /// <summary>ESC and every C1 control end a plain-text run in ground.</summary>
    private static readonly SearchValues<char> GroundSearch = SearchValues.Create(
        [Esc, .. Enumerable.Range(0x80, 0x20).Select(code => (char)code)]);

    private State _state = State.Ground;
    private int _parameter;
    private char _intermediate;

    /// <summary>
    /// The text to show: the same string instance when nothing was cut.
    /// <paramref name="blocked"/> is true when an OSC 52 was cancelled in it.
    /// </summary>
    public string Filter(string text, out bool blocked)
    {
        ArgumentNullException.ThrowIfNull(text);
        blocked = false;

        // The output equals the input up to `kept`; a builder is made only at
        // the first change.
        StringBuilder? output = null;
        int kept = 0;
        int at = 0;
        while (at < text.Length)
        {
            if (_state == State.Ground)
            {
                // Only ESC and C1 controls leave the plain-text run: skip it with a vectorised search.
                int found = text.AsSpan(at).IndexOfAny(GroundSearch);
                if (found < 0)
                {
                    break;
                }

                int escape = at + found;
                if (text[escape] == Esc)
                {
                    Escape(Esc);
                }
                else
                {
                    Cut(text, escape, ref output, ref kept);
                }

                at = escape + 1;
                continue;
            }

            char c = text[at];
            if (c is >= '\u0080' and <= '\u009f')
            {
                // C1 controls are ignored by the control unless enabled: cut
                // them and leave the parser where it was.
                Cut(text, at, ref output, ref kept);
                at++;
                continue;
            }

            switch (_state)
            {
                case State.Escape:
                    Escape(c);
                    break;

                case State.OscParam:
                    if (char.IsAsciiDigit(c))
                    {
                        _parameter = Math.Min((_parameter * 10) + (c - '0'), MaxParameter);
                    }
                    else if (c == ';')
                    {
                        if (_parameter == 52)
                        {
                            // CAN in place of the ';': the control cancels the
                            // sequence, and the rest of it is dropped here.
                            Cut(text, at, ref output, ref kept);
                            _ = output!.Append(Can);
                            blocked = true;
                            _state = State.Blocked;
                        }
                        else
                        {
                            _state = State.Ground;
                        }
                    }
                    else if (c is Bel or Can or Sub)
                    {
                        _state = State.Ground;
                    }
                    else if (c == Esc)
                    {
                        _state = State.Escape;
                    }

                    // Anything else: the control ignores it there.
                    break;

                case State.DcsParam:
                    if (c is >= ' ' and <= '/')
                    {
                        _intermediate = c;
                    }
                    else if (c is >= '@' and <= '~')
                    {
                        if (_intermediate == '!' && c == 'z')
                        {
                            // DECDMAC: a macro could replay an OSC 52 inside the
                            // control, behind this guard. CAN cancels it, its body is dropped.
                            Cut(text, at, ref output, ref kept);
                            _ = output!.Append(Can);
                            _state = State.Blocked;
                        }
                        else
                        {
                            _state = State.Ground;
                        }
                    }
                    else if (c is Can or Sub)
                    {
                        _state = State.Ground;
                    }
                    else if (c == Esc)
                    {
                        _state = State.Escape;
                    }

                    // Digits, ';' and other intermediates: still the DCS's head.
                    break;

                case State.CsiParam:
                    if (c is >= ' ' and <= '/')
                    {
                        _intermediate = c;
                    }
                    else if (c is >= '@' and <= '~')
                    {
                        if (_intermediate == '*' && c == 'z')
                        {
                            // DECDMAC's macro call: CAN cancels its replay.
                            Cut(text, at, ref output, ref kept);
                            _ = output!.Append(Can);
                        }

                        _state = State.Ground;
                    }
                    else if (c is Can or Sub)
                    {
                        _state = State.Ground;
                    }
                    else if (c == Esc)
                    {
                        _state = State.Escape;
                    }

                    // Parameters, intermediates and other controls: still the CSI's head.
                    break;

                case State.Blocked:
                    Cut(text, at, ref output, ref kept);
                    if (c is Bel or Can or Sub)
                    {
                        _state = State.Ground;
                    }
                    else if (c == Esc)
                    {
                        // Held: ST ends the string, anything else starts a sequence.
                        _state = State.BlockedEscape;
                    }

                    break;

                case State.BlockedEscape:
                    if (c == '\\')
                    {
                        Cut(text, at, ref output, ref kept);
                        _state = State.Ground;
                    }
                    else
                    {
                        // The held ESC goes out before this character, which
                        // then passes as it would after an ESC.
                        Cut(text, at, ref output, ref kept);
                        _ = output!.Append(Esc);
                        kept = at;
                        Escape(c);
                    }

                    break;
            }

            at++;
        }

        if (output is null)
        {
            return text;
        }

        return output.Append(text, kept, text.Length - kept).ToString();
    }

    /// <summary>Back to ground: a new connection, or the setting changed.</summary>
    public void Reset()
    {
        _state = State.Ground;
        _parameter = 0;
        _intermediate = '\0';
    }

    /// <summary>The character after an ESC, as the control's escape state takes it.</summary>
    private void Escape(char c)
    {
        if (c == ']')
        {
            _state = State.OscParam;
            _parameter = 0;
        }
        else if (c == 'P')
        {
            _state = State.DcsParam;
            _intermediate = '\0';
        }
        else if (c == '[')
        {
            _state = State.CsiParam;
            _intermediate = '\0';
        }
        else if (c is Can or Sub)
        {
            _state = State.Ground;
        }
        else if (c == Esc || c < ' ' || c == '\u007f')
        {
            // Another ESC starts over; other C0 and DEL leave the escape as it is.
            _state = State.Escape;
        }
        else
        {
            _state = State.Ground;
        }
    }

    /// <summary>Drops the character at <paramref name="at"/>: what came before it is kept.</summary>
    private static void Cut(string text, int at, ref StringBuilder? output, ref int kept)
    {
        output ??= new StringBuilder(text.Length);
        _ = output.Append(text, kept, at - kept);
        kept = at + 1;
    }
}
