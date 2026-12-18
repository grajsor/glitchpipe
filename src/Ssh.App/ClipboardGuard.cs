using System.Text;

namespace Ssh.App;

/// <summary>
/// Keeps a server from setting the clipboard (PLAN.md 6): it follows the
/// server's output the way the terminal control's parser does
/// (<see cref="VtModes"/>: C1 ignored, CAN and SUB cancel, other C0 and DEL
/// leave the state alone) and, at the <c>;</c> that makes a sequence an
/// OSC 52, puts CAN in its place. The control cancels the sequence itself, and
/// the rest of that OSC, up to its BEL, CAN, SUB or ST, is dropped. Nothing is
/// held back or rebuilt otherwise, so every other byte reaches the control as
/// it came. One per terminal; not thread-safe (the bridge calls it under its
/// lock).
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
    }

    private const char Esc = '\u001b';
    private const char Can = '\u0018';
    private const char Sub = '\u001a';
    private const char Bel = '\a';

    // C1 forms the control takes after DECAC1 (ESC SP 7): OSC, DCS and ST (review F019).
    private const char C1Osc = '\u009d';
    private const char C1Dcs = '\u0090';
    private const char C1St = '\u009c';

    /// <summary>An OSC number stops growing here: past it, it is no number the guard cares about.</summary>
    private const int MaxParameter = 100_000;

    private State _state = State.Ground;
    private int _parameter;
    private bool _star;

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
                // Only ESC and the C1 OSC and DCS leave Ground: skip plain text with a vectorised search.
                int escape = text.IndexOfAny([Esc, C1Osc, C1Dcs], at);
                if (escape < 0)
                {
                    break;
                }

                Escape(text[escape] switch { C1Osc => ']', C1Dcs => 'P', _ => Esc });
                at = escape + 1;
                continue;
            }

            char c = text[at];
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
                    else if (c is Bel or Can or Sub or C1St)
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
                    if (c == '*')
                    {
                        _star = true;
                    }
                    else if (c is >= '@' and <= '~')
                    {
                        if (_star && c == '{')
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

                case State.Blocked:
                    Cut(text, at, ref output, ref kept);
                    if (c is Bel or Can or Sub or C1St)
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
            _star = false;
        }
        else if (c is Can or Sub)
        {
            _state = State.Ground;
        }
        else if (c == Esc || c < ' ' || c == '\u007f' || c is >= '\u0080' and <= '\u009f')
        {
            // Another ESC starts over; other C0, DEL and C1 leave the escape as it is.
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
