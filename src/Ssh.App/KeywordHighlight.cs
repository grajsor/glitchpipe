using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Ssh.App;

/// <summary>
/// The keyword highlight lines (PLAN.md 6): words a line holds, the list the
/// terminal control takes, and the hits the Settings preview colours.
/// </summary>
public static class KeywordHighlight
{
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>
    /// How long one preview regex may run on a sample line: the preview runs
    /// on every keystroke, and a runaway pattern must not hold the Settings
    /// window. The control leaves a regex out that needs more than 64 ms for a
    /// look at the screen (PLAN.md 6), by ICU's own count.
    /// </summary>
    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// What a terminal often shows and the preview's own lines do not have: a
    /// hash, a long number, a sentence. A regex that repeats a repetition tries
    /// every way to split them.
    /// </summary>
    private const string LongWords =
        "commit 3f9a1c0d7be24586fa90c1d2e3b4a5968778f0e1 " +
        "11111111112222222222333333333344444444445555555555 " +
        "the quick brown fox jumps over the lazy dog and runs away again";

    /// <summary>
    /// The four lines' colours in a scheme, as 0xRRGGBB: its bright ones, but the
    /// normal ones in Solarized Dark, whose bright ones are mostly greys, and in Light, whose bright ones are its darker ones.
    /// </summary>
    public static (int Red, int Yellow, int Green, int Cyan) Colours(ColorScheme scheme)
    {
        int[] colours = ColorSchemes.Palette(scheme).Colors;
        int first = scheme is ColorScheme.SolarizedDark or ColorScheme.Light ? 0 : 8;
        return (colours[first + 1], colours[first + 3], colours[first + 2], colours[first + 6]);
    }

    /// <summary>The four lines and their colours: red, yellow, green, cyan.</summary>
    private static IEnumerable<(string Name, string Line, int Colour)> Lines(AppSettings settings)
    {
        (int red, int yellow, int green, int cyan) = Colours(settings.ColorScheme);
        yield return ("red", settings.HighlightRed, red);
        yield return ("yellow", settings.HighlightYellow, yellow);
        yield return ("green", settings.HighlightGreen, green);
        yield return ("cyan", settings.HighlightCyan, cyan);
    }

    /// <summary>
    /// Splits one line into tokens on whitespace. A token starting with <c>/</c>
    /// is a regex that ends at the next <c>/</c> followed by whitespace or the
    /// end, so a regex may hold spaces; an unclosed <c>/…</c> is a plain word.
    /// Empty tokens are dropped.
    /// </summary>
    public static IReadOnlyList<(string Text, bool Regex)> Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var tokens = new List<(string Text, bool Regex)>();
        int i = 0;
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i]))
            {
                i++;
                continue;
            }

            if (line[i] == '/')
            {
                int close = -1;
                for (int j = i + 1; j < line.Length; j++)
                {
                    if (line[j] == '/' && (j + 1 == line.Length || char.IsWhiteSpace(line[j + 1])))
                    {
                        close = j;
                        break;
                    }
                }

                if (close >= 0)
                {
                    if (close > i + 1)
                    {
                        tokens.Add((line[(i + 1)..close], true));
                    }

                    i = close + 1;
                    continue;
                }
            }

            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            tokens.Add((line[start..i], false));
        }

        return tokens;
    }

    /// <summary>
    /// The control's list: one entry per token, red then yellow, green and
    /// cyan, as <c>RRGGBB\tw\ttext</c> or <c>RRGGBB\tr\tpattern</c>; empty when
    /// highlighting is off or every line is empty. The colours are those of
    /// <paramref name="scheme"/>, the terminal's own, else of the settings'.
    /// </summary>
    public static string Spec(AppSettings settings, ColorScheme? scheme = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.HighlightKeywords)
        {
            return string.Empty;
        }

        var entries = new List<string>();
        foreach ((_, string line, int colour) in Lines(settings with { ColorScheme = scheme ?? settings.ColorScheme }))
        {
            string hex = colour.ToString("X6", CultureInfo.InvariantCulture);
            foreach ((string text, bool regex) in Parse(line))
            {
                entries.Add($"{hex}\t{(regex ? 'r' : 'w')}\t{text}");
            }
        }

        return string.Join('\n', entries);
    }

    /// <summary>
    /// The hits in one line of text under the control's rules: whole words,
    /// case ignored, leftmost then longest, no overlaps; regexes case ignored,
    /// a plain hit winning over an overlapping regex hit; none when
    /// highlighting is off. The regexes in <paramref name="leftOut"/> are not
    /// tried.
    /// </summary>
    public static IReadOnlyList<(int Start, int Length, int Colour)> Match(string text, AppSettings settings, IReadOnlyCollection<string>? leftOut = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.HighlightKeywords)
        {
            return Array.Empty<(int, int, int)>();
        }

        var words = new List<(string Text, int Colour, bool CheckBefore, bool CheckAfter)>();
        var regexes = new List<(string Pattern, int Colour)>();
        foreach ((_, string line, int colour) in Lines(settings))
        {
            foreach ((string token, bool regex) in Parse(line))
            {
                if (regex)
                {
                    if (leftOut?.Contains(token) != true)
                    {
                        regexes.Add((token, colour));
                    }
                }
                else
                {
                    words.Add((
                        token.ToLowerInvariant(),
                        colour,
                        IsWordChar(token[0]),
                        IsWordChar(token[^1])));
                }
            }
        }

        // By first character, longest first; equal words keep their spec order.
        words = words
            .OrderBy(word => word.Text[0])
            .ThenByDescending(word => word.Text.Length)
            .ToList();
        Dictionary<char, List<(string Text, int Colour, bool CheckBefore, bool CheckAfter)>> byFirst =
            words.GroupBy(word => word.Text[0]).ToDictionary(group => group.Key, group => group.ToList());

        var hits = new List<(int Start, int Length, int Colour)>();
        int position = 0;
        while (position < text.Length)
        {
            char lower = char.ToLowerInvariant(text[position]);
            bool matched = false;
            if (byFirst.TryGetValue(lower, out List<(string Text, int Colour, bool CheckBefore, bool CheckAfter)>? candidates))
            {
                foreach ((string word, int colour, bool checkBefore, bool checkAfter) in candidates)
                {
                    int length = word.Length;
                    if (length > text.Length - position ||
                        (checkBefore && position > 0 && IsWordChar(text[position - 1])) ||
                        (checkAfter && position + length < text.Length && IsWordChar(text[position + length])))
                    {
                        continue;
                    }

                    bool same = true;
                    for (int k = 1; k < length; k++)
                    {
                        if (char.ToLowerInvariant(text[position + k]) != word[k])
                        {
                            same = false;
                            break;
                        }
                    }

                    if (same)
                    {
                        hits.Add((position, length, colour));
                        position += length;
                        matched = true;
                        break;
                    }
                }
            }

            if (!matched)
            {
                position++;
            }
        }

        foreach ((string pattern, int colour) in regexes)
        {
            Regex regex;
            try
            {
                regex = new Regex(pattern, MatchOptions, PreviewTimeout);
            }
            catch (ArgumentException)
            {
                // The preview keeps drawing while the field holds a regex .NET
                // cannot parse; Save refuses it through TryValidate.
                continue;
            }

            try
            {
                foreach (Match match in regex.Matches(text))
                {
                    int start = match.Index;
                    int end = start + match.Length;
                    if (match.Length == 0 || hits.Any(hit => start < hit.Start + hit.Length && hit.Start < end))
                    {
                        continue;
                    }

                    hits.Add((start, match.Length, colour));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A runaway pattern colours nothing more in the preview.
            }
        }

        hits.Sort((left, right) => left.Start.CompareTo(right.Start));
        return hits;
    }

    /// <summary>The regexes that need too long, with their lines' colours; none when highlighting is off.</summary>
    public static IReadOnlyList<(string Colour, string Pattern)> TooSlow(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var slow = new List<(string Colour, string Pattern)>();
        if (!settings.HighlightKeywords)
        {
            return slow;
        }

        foreach ((string name, string line, _) in Lines(settings))
        {
            foreach ((string pattern, bool regex) in Parse(line))
            {
                if (!regex)
                {
                    continue;
                }

                try
                {
                    _ = new Regex(pattern, MatchOptions, PreviewTimeout).Count(LongWords);
                }
                catch (RegexMatchTimeoutException)
                {
                    slow.Add((name, pattern));
                }
                catch (ArgumentException)
                {
                    // Not a regex .NET can parse: TryValidate says so.
                }
            }
        }

        return slow;
    }

    /// <summary>The problem a line has for <see cref="AppSettings.TryValidate"/>, or null.</summary>
    internal static string? InvalidRegex(string line)
    {
        foreach ((string text, bool regex) in Parse(line))
        {
            if (!regex)
            {
                continue;
            }

            try
            {
                _ = new Regex(text, MatchOptions);
            }
            catch (ArgumentException ex)
            {
                return $"/{text}/ is not a valid regex ({ex.Message})";
            }
        }

        return null;
    }

    /// <summary>
    /// The first regex that .NET reads and the terminal's own regex library
    /// (Windows' icu.dll) does not, as Settings refuses it; null when there is
    /// none or highlighting is off. The terminal leaves such a one out without
    /// a word. Not a rule for the file: a line there keeps its other words.
    /// </summary>
    public static string? NotForTerminal(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.HighlightKeywords)
        {
            return null;
        }

        foreach ((string name, string line, _) in Lines(settings))
        {
            foreach ((string text, bool regex) in Parse(line))
            {
                if (regex && !TerminalReads(text))
                {
                    return $"highlight {name}: /{text}/ is not a regex the terminal can read";
                }
            }
        }

        return null;
    }

    private static bool TerminalReads(string pattern)
    {
        try
        {
            int status = 0;
            IntPtr regex = uregex_open(pattern, pattern.Length, IcuCaseInsensitive, IntPtr.Zero, ref status);
            if (regex != IntPtr.Zero)
            {
                uregex_close(regex);
            }

            return status <= 0; // above 0 is an error, below a warning
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true; // nothing to ask: the terminal decides
        }
    }

    /// <summary>The flag the control opens its regexes with.</summary>
    private const uint IcuCaseInsensitive = 2;

    [DllImport("icu.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr uregex_open(string pattern, int length, uint flags, IntPtr parseError, ref int status);

    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void uregex_close(IntPtr regex);

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
