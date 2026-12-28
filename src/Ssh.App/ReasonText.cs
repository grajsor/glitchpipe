namespace Ssh.App;

/// <summary>How a run of the ended card's text is drawn (PLAN.md 3.13).</summary>
public enum ReasonPart
{
    /// <summary>Everything but the list's numbers.</summary>
    Plain,

    /// <summary>A list item's digits, drawn white.</summary>
    Number,

    /// <summary>The <c>)</c> after a list item's digits, drawn in the accent.</summary>
    Paren,
}

/// <summary>
/// Windows' disconnect text for the ended RDP card: cut after its numbered list and split into runs, so the numbers
/// stand out (PLAN.md 3.13).
/// </summary>
public static class ReasonText
{
    private const int MaxDigits = 2;

    /// <summary>
    /// Cuts Windows' text after its numbered list, so the advice that follows ("Make sure …") is dropped. A text with
    /// no numbered item is unchanged.
    /// </summary>
    public static string ForCard(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        if (LastMarker(description) is not { } last)
        {
            return description;
        }

        if (description.Contains('\n'))
        {
            // Text with line breaks: keep everything up to the last numbered line, that line too.
            int lineEnd = description.IndexOf('\n', last + 1);
            string kept = lineEnd < 0 ? description : description[..lineEnd];
            return kept.TrimEnd('\r', ' ', '\t');
        }

        // One line: cut before the first word with a capital letter that follows the last item's first word; that is
        // Windows' advice. Each item then gets a line of its own, as in the form with lines.
        int at = description.IndexOf(')', last) + 1;
        while (at < description.Length && char.IsWhiteSpace(description[at]))
        {
            at++;
        }

        while (at < description.Length && !char.IsWhiteSpace(description[at]))
        {
            at++;
        }

        while (at < description.Length)
        {
            while (at < description.Length && char.IsWhiteSpace(description[at]))
            {
                at++;
            }

            if (at >= description.Length)
            {
                break;
            }

            if (char.IsUpper(description[at]))
            {
                return OneItemPerLine(description[..at].TrimEnd());
            }

            while (at < description.Length && !char.IsWhiteSpace(description[at]))
            {
                at++;
            }
        }

        return OneItemPerLine(description);
    }

    /// <summary>Starts each numbered item of a one-line text on a line of its own.</summary>
    private static string OneItemPerLine(string text)
    {
        var lines = new System.Text.StringBuilder(text.Length + 8);
        foreach ((string run, ReasonPart part) in Parts(text))
        {
            if (part == ReasonPart.Number && lines.Length > 0)
            {
                while (lines.Length > 0 && lines[^1] == ' ')
                {
                    lines.Length--;
                }

                lines.Append('\n');
            }

            lines.Append(run);
        }

        return lines.ToString();
    }

    /// <summary>
    /// Splits <paramref name="text"/> into runs: each numbered item's digits (<see cref="ReasonPart.Number"/>), its
    /// <c>)</c> (<see cref="ReasonPart.Paren"/>) and everything else (<see cref="ReasonPart.Plain"/>). The runs joined
    /// give the input.
    /// </summary>
    public static IReadOnlyList<(string Text, ReasonPart Part)> Parts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var runs = new List<(string Text, ReasonPart Part)>();
        int plainStart = 0;
        int at = 0;
        while (at < text.Length)
        {
            if (MarkerAt(text, at) is not { } digits)
            {
                at++;
                continue;
            }

            if (at > plainStart)
            {
                runs.Add((text[plainStart..at], ReasonPart.Plain));
            }

            runs.Add((text.Substring(at, digits), ReasonPart.Number));
            runs.Add((")", ReasonPart.Paren));
            at += digits + 1;
            plainStart = at;
        }

        if (plainStart < text.Length)
        {
            runs.Add((text[plainStart..], ReasonPart.Plain));
        }

        return runs;
    }

    /// <summary>The index of the last list item's first digit, if the text has one.</summary>
    private static int? LastMarker(string text)
    {
        for (int at = text.Length - 1; at >= 0; at--)
        {
            if (char.IsAsciiDigit(text[at]) && MarkerAt(text, at) is not null)
            {
                return at;
            }
        }

        return null;
    }

    /// <summary>How many digits the list item starting at <paramref name="at"/> has; null when no item starts there.</summary>
    private static int? MarkerAt(string text, int at)
    {
        if (!char.IsAsciiDigit(text[at]))
        {
            return null;
        }

        int digits = 0;
        while (at + digits < text.Length && char.IsAsciiDigit(text[at + digits]) && digits < MaxDigits)
        {
            digits++;
        }

        if (digits == 0 || at + digits >= text.Length || text[at + digits] != ')')
        {
            return null;
        }

        return AtItemStart(text, at) ? digits : null;
    }

    /// <summary>
    /// True at the text's start, after a line break, or after a space when there is a colon somewhere before it
    /// (Windows' one-line "reasons: 1)" form).
    /// </summary>
    private static bool AtItemStart(string text, int at)
    {
        if (at == 0)
        {
            return true;
        }

        char before = text[at - 1];
        if (before is '\r' or '\n')
        {
            return true;
        }

        return before == ' ' && text.IndexOf(':', 0, at) >= 0;
    }
}
