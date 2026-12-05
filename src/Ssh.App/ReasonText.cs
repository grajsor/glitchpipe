namespace Ssh.App;

/// <summary>How a run of the ended card's text is drawn (PLAN.md 3.13).</summary>
public enum ReasonPart
{
    /// <summary>Everything but the list's numbers: the text as it is.</summary>
    Plain,

    /// <summary>A list item's digits, drawn white.</summary>
    Number,

    /// <summary>The <c>)</c> after a list item's digits, drawn in the accent.</summary>
    Paren,
}

/// <summary>
/// Windows' disconnect text for the ended RDP card: cut after its numbered
/// list, split into runs so the numbers stand out (PLAN.md 3.13).
/// </summary>
public static class ReasonText
{
    /// <summary>A list item's number has at most this many digits.</summary>
    private const int MaxDigits = 2;

    /// <summary>
    /// Windows' text cut after its numbered list. The advice after the list
    /// ("Make sure …") is dropped; a text with no numbered item is unchanged.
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
            // Lines: keep everything through the last numbered line.
            int lineEnd = description.IndexOf('\n', last + 1);
            string kept = lineEnd < 0 ? description : description[..lineEnd];
            return kept.TrimEnd('\r', ' ', '\t');
        }

        // One line: after the item's first word, cut before the first later
        // word that starts with an upper-case letter (Windows' advice). Each
        // item then starts a line of its own, as the lines form has it.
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
    /// Splits <paramref name="text"/> into runs: each numbered item's digits
    /// (<see cref="ReasonPart.Number"/>) and its <c>)</c>
    /// (<see cref="ReasonPart.Paren"/>), everything else
    /// <see cref="ReasonPart.Plain"/>. Concatenating the runs gives the input.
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

    /// <summary>The digits of a list item starting at <paramref name="at"/>, if one does.</summary>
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
    /// At the text's start, after a line break, or after a space whose text
    /// before it holds a colon (Windows' one-line "reasons: 1)" form).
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
