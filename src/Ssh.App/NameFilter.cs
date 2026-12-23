namespace Ssh.App;

/// <summary>
/// The names a pane's filter shows (PLAN.md 7.1): plain text fits anywhere in a
/// name, a word with <c>*</c> or <c>?</c> is for the whole name, one that ends in
/// a separator is for folders alone, and one of several with <c>;</c> between is enough.
/// </summary>
public sealed class NameFilter
{
    private readonly Word[] _words;

    private NameFilter(Word[] words) => _words = words;

    public static NameFilter None { get; } = new([]);

    /// <summary>Nothing is typed, or only blanks and <c>;</c>: everything is shown.</summary>
    public bool IsEmpty => _words.Length == 0;

    /// <summary>Every text is a filter: one no name can fit, as <c>a/b</c>, shows nothing.</summary>
    public static NameFilter Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = new List<Word>();
        foreach (string word in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            bool folders = word[^1] is '/' or '\\';
            string name = folders ? word[..^1] : word;
            words.Add(new Word(name, name.AsSpan().IndexOfAny('*', '?') >= 0, folders));
        }

        return words.Count == 0 ? None : new NameFilter([.. words]);
    }

    public bool Fits(string name, bool folder)
    {
        ArgumentNullException.ThrowIfNull(name);
        foreach (Word word in _words)
        {
            if ((folder || !word.Folders) &&
                (word.Pattern
                    ? FileWords.MatchesWhole(word.Text, name, ignoreCase: true)
                    : name.Contains(word.Text, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct Word(string Text, bool Pattern, bool Folders);
}
