using System.Buffers;
using System.Globalization;
using System.Text;

namespace Ssh.App;

/// <summary>
/// The plain-text filter for a session log (PLAN.md 5): every escape sequence
/// is removed (CSI, OSC, DCS, SOS/PM/APC and two-byte ESC), C0 controls except
/// tab and line feed are removed, and so is CR. With timestamps, each line
/// starts with the time its first character arrived.
/// </summary>
public sealed class LogText
{
    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        Csi,
        Osc,
        OscEscape,
        String,
        StringEscape,
    }

    /// <summary>
    /// Every character the filter must look at: ESC, the C0 controls, DEL and
    /// the C1 controls. A run between two of them is text the ground state
    /// keeps whole (vetting I-4).
    /// </summary>
    private static readonly SearchValues<char> Special = BuildSpecial();

    private readonly Func<DateTime> _clock;
    private readonly bool _timestamps;
    private State _state = State.Ground;
    private bool _lineStart = true;

    /// <summary>The chunk's one stamp: every line of a chunk arrived together (vetting I-4).</summary>
    private string? _stamp;

    public LogText(Func<DateTime> clock, bool timestamps = false)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _timestamps = timestamps;
    }

    /// <summary>The readable text of one chunk, with the parser's state carried between chunks.</summary>
    public string Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _stamp = null;
        var output = new StringBuilder(text.Length);
        int at = 0;
        while (at < text.Length)
        {
            // In the ground state a run of ordinary text is kept whole: only
            // the characters around an escape need the parser (vetting I-4).
            if (_state == State.Ground)
            {
                int next = text.AsSpan(at).IndexOfAny(Special);
                int run = next < 0 ? text.Length - at : next;
                if (run > 0)
                {
                    if (_timestamps && _lineStart)
                    {
                        Stamp(output);
                        _lineStart = false;
                    }

                    output.Append(text.AsSpan(at, run));
                    at += run;
                    if (next < 0)
                    {
                        break;
                    }
                }
            }

            Step(text[at], output);
            at++;
        }

        return output.ToString();
    }

    private static SearchValues<char> BuildSpecial()
    {
        Span<char> characters = stackalloc char[0x20 + 1 + 0x20];
        int at = 0;
        for (char character = '\0'; character < ' '; character++)
        {
            characters[at++] = character;
        }

        characters[at++] = '\u007f';
        for (char character = '\u0080'; character <= '\u009f'; character++)
        {
            characters[at++] = character;
        }

        return SearchValues.Create(characters[..at]);
    }

    private void Stamp(StringBuilder output)
    {
        _stamp ??= _clock().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        output.Append('[').Append(_stamp).Append("] ");
    }

    private void Step(char c, StringBuilder output)
    {
        // The output parser ignores C1 controls entirely.
        if (c is >= '\u0080' and <= '\u009f')
        {
            return;
        }

        if (c != '\u001b' && (c < ' ' || c == '\u007f'))
        {
            switch (c)
            {
                case '\u0018':
                case '\u001a':
                    // CAN and SUB cancel any sequence in progress.
                    _state = State.Ground;
                    break;
                case '\a':
                    if (_state == State.Osc)
                    {
                        _state = State.Ground;
                    }

                    break;
                // Inside a title or a picture the terminal does not act on
                // these; inside a CSI, or after an ESC, it does.
                case '\n' or '\t' when _state is not (State.Osc or State.String):
                    Emit(c, output);
                    break;
                // CR and every other C0 control are removed.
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
                else
                {
                    Emit(c, output);
                }

                break;

            case State.Escape:
                _state = c switch
                {
                    '[' => State.Csi,
                    ']' => State.Osc,
                    'P' or 'X' or '^' or '_' => State.String,
                    >= ' ' and <= '/' => State.EscapeIntermediate,
                    '\u001b' => State.Escape,
                    _ => State.Ground,
                };
                break;

            case State.EscapeIntermediate:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }
                else if (c is < ' ' or > '/')
                {
                    // The final byte of a three-byte escape (ESC ( B and so on):
                    // it ends the sequence without being text.
                    _state = State.Ground;
                }

                break;

            case State.Csi:
                if (c == '\u001b')
                {
                    _state = State.Escape;
                }
                else if (c is >= '@' and <= '~')
                {
                    _state = State.Ground;
                }

                break;

            case State.Osc:
                if (c == '\a')
                {
                    _state = State.Ground;
                }
                else if (c == '\u001b')
                {
                    _state = State.OscEscape;
                }

                break;

            case State.OscEscape:
                if (c == '\\')
                {
                    _state = State.Ground;
                }
                else if (c != '\u001b')
                {
                    // ESC ends the OSC; the next character starts an escape.
                    _state = State.Escape;
                    Step(c, output);
                }

                break;

            case State.String:
                if (c == '\u001b')
                {
                    _state = State.StringEscape;
                }

                break;

            case State.StringEscape:
                if (c == '\\')
                {
                    _state = State.Ground;
                }
                else if (c != '\u001b')
                {
                    // ESC ends the string as the terminal ends it; the next
                    // character starts an escape, as after an OSC (review F047).
                    _state = State.Escape;
                    Step(c, output);
                }

                break;
        }
    }

    private void Emit(char c, StringBuilder output)
    {
        if (c == '\n')
        {
            output.Append('\n');
            _lineStart = true;
            return;
        }

        if (_timestamps && _lineStart)
        {
            Stamp(output);
            _lineStart = false;
        }

        output.Append(c);
    }
}
