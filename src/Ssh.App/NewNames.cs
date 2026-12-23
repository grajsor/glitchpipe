using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ssh.App;

/// <summary>What the rename window does with the letters of a new name (PLAN.md 7.1).</summary>
public enum RenameLetters
{
    Unchanged,
    AllSmall,
    AllCapitals,
    FirstBig,
    EveryWord,
}

/// <summary>
/// What the rename window's fields say (PLAN.md 7.1), at first as they are here. The
/// numbers are the text typed, so that what is saved comes back as it was.
/// </summary>
public sealed record RenameFields
{
    public string Name { get; init; } = "[N]";

    public string Ending { get; init; } = "[E]";

    public string Start { get; init; } = "1";

    public string Step { get; init; } = "1";

    public string Digits { get; init; } = "3";

    public string Search { get; init; } = string.Empty;

    public string Replace { get; init; } = string.Empty;

    public bool Expression { get; init; }

    public bool OnlyFirst { get; init; }

    public bool MatchCase { get; init; }

    public bool InEnding { get; init; } = true;

    public RenameLetters Letters { get; init; }
}

/// <summary>The part of the rename window a problem belongs to.</summary>
internal enum RenamePart
{
    Name,
    Ending,
    Number,
    Search,
}

/// <summary>Why no name can be worked out; the detail is the regular expression's own reason.</summary>
internal sealed record RenameProblem(RenamePart Part, string Text, string Detail = "");

/// <summary>One file's new name, which parts of it are new, and why it cannot be used; empty when it can.</summary>
internal sealed record NewName(string Text, IReadOnlyList<(int From, int Count)> New, bool Stays, string Problem);

/// <summary>
/// Works out the new names of the rename window (PLAN.md 7.1): the codes, search and
/// replace, the letters, and then whether the folder can take them. It renames nothing.
/// </summary>
internal sealed class NewNames
{
    /// <summary>What a name that is taken says; the window counts these apart.</summary>
    public const string Taken = "is there already";

    /// <summary>For all the names together: an expression can take longer than anyone waits.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private const int MostDigits = 10;

    private NewNames(IReadOnlyList<NewName> names, RenameProblem? problem)
    {
        Names = names;
        Problem = problem;
        Staying = names.Count(name => name.Stays);
        Wrong = names.Count(name => name.Problem.Length > 0);
        AllWrongAreTaken = names.All(name => name.Problem is "" or Taken);
    }

    /// <summary>In the order of the files; none when there is a <see cref="Problem"/>.</summary>
    public IReadOnlyList<NewName> Names { get; }

    public RenameProblem? Problem { get; }

    public int Staying { get; }

    public int Changing => Names.Count - Staying;

    public int Wrong { get; }

    public bool AllWrongAreTaken { get; }

    /// <summary>There is something to rename and nothing against it.</summary>
    public bool CanRename => Problem is null && Wrong == 0 && Changing > 0;

    /// <param name="files">The files to rename, in the pane's order.</param>
    /// <param name="folder">Every name in the folder.</param>
    /// <param name="fields">What the window says.</param>
    /// <param name="local">This PC's folder: its names ignore case, and Windows must hold them.</param>
    /// <param name="stop">Something else was typed meanwhile.</param>
    public static NewNames WorkOut(
        IReadOnlyList<FileEntry> files,
        IReadOnlyCollection<string> folder,
        RenameFields fields,
        bool local,
        CancellationToken stop)
    {
        if (!TryRead(fields.Name, RenamePart.Name, out List<Part> name, out RenameProblem? problem) ||
            !TryRead(fields.Ending, RenamePart.Ending, out List<Part> ending, out problem))
        {
            return new NewNames([], problem);
        }

        long start = 0, step = 0;
        int digits = 0;
        if (name.Concat(ending).Any(part => part.Kind == PartKind.Number) &&
            !TryReadNumbers(fields, out start, out step, out digits, out problem))
        {
            return new NewNames([], problem);
        }

        Searcher? searcher = null;
        if (fields.Search.Length > 0)
        {
            try
            {
                searcher = new Searcher(fields, Patience);
            }
            catch (ArgumentException ex)
            {
                return new NewNames([], new RenameProblem(RenamePart.Search, "not a regular expression", ex.Message));
            }
        }

        var texts = new List<Draft>(files.Count);
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                var source = new Source(files[i], (start + (step * i)).ToString("D" + digits, CultureInfo.InvariantCulture));
                texts.Add(Make(source, name, ending, fields, searcher));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new NewNames([], new RenameProblem(RenamePart.Search, "takes too long"));
        }
        catch (ArgumentException ex) when (searcher is not null)
        {
            // The $ of what takes its place, which is only read at the first find.
            return new NewNames([], new RenameProblem(RenamePart.Search, "cannot replace with that", ex.Message));
        }

        return new NewNames(Check(files, texts, folder, local), null);
    }

    /// <summary>
    /// Where a code goes that is put in at this place: behind the code the place is in,
    /// such as one whose numbers are still selected.
    /// </summary>
    public static int PlaceForCode(string text, int at)
    {
        for (int i = 0; i < at; i++)
        {
            if (text[i] == '[')
            {
                int end = CodeEnd(text, i);
                if (at < end)
                {
                    return text[end - 1] == ']' ? end : at;
                }

                i = end - 1;
            }
        }

        return at;
    }

    private static Draft Make(Source source, List<Part> name, List<Part> ending, RenameFields fields, Searcher? searcher)
    {
        Draft made = Expand(name, source);
        bool inEnding = fields.InEnding || source.IsFolder;
        if (searcher is not null && !inEnding)
        {
            made = searcher.Replace(made);
        }

        if (!source.IsFolder)
        {
            Draft after = Expand(ending, source);
            if (after.Length > 0)
            {
                made.Add(".", isNew: source.Ending.Length == 0);
                made.Add(after);
            }
        }

        if (searcher is not null && inEnding)
        {
            made = searcher.Replace(made);
        }

        return fields.Letters == RenameLetters.Unchanged ? made : WithLetters(made, fields.Letters, source.IsFolder);
    }

    private static Draft Expand(List<Part> parts, Source source)
    {
        var made = new Draft();
        foreach (Part part in parts)
        {
            switch (part.Kind)
            {
                case PartKind.Text:
                    made.Add(part.Text, isNew: true);
                    break;
                case PartKind.Name:
                    made.Add(Characters(source.Name, part.From, part.To), isNew: false);
                    break;
                case PartKind.Ending:
                    made.Add(Characters(source.Ending, part.From, part.To), isNew: false);
                    break;
                case PartKind.Number:
                    made.Add(source.Number, isNew: true);
                    break;
                default:
                    made.Add(DateText(source.Changed, part.Text), isNew: true);
                    break;
            }
        }

        return made;
    }

    /// <summary>The characters from one to another as a reader counts them: one with an accent of its own, or an emoji, is never cut.</summary>
    private static string Characters(string text, int from, int to)
    {
        if (from == 1 && to == int.MaxValue)
        {
            return text;
        }

        int[] starts = StringInfo.ParseCombiningCharacters(text);
        return from > starts.Length
            ? string.Empty
            : text[starts[from - 1]..(to >= starts.Length ? text.Length : starts[to])];
    }

    /// <summary>Empty for a file whose server gives it no time: no date is made up.</summary>
    private static string DateText(DateTime? changed, string code)
    {
        if (changed is not { } time)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        foreach (char letter in code)
        {
            _ = text.Append(
                time.ToString(
                    letter switch
                    {
                        'Y' => "yyyy",
                        'y' => "yy",
                        'M' => "MM",
                        'D' => "dd",
                        'h' => "HH",
                        'm' => "mm",
                        _ => "ss",
                    },
                    CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>The dot before the ending: the last one, unless it is the first character or nothing follows it; -1 for none, as for a folder.</summary>
    private static int EndingDot(string name, bool isFolder)
    {
        int dot = name.LastIndexOf('.');
        return isFolder || dot <= 0 || dot == name.Length - 1 ? -1 : dot;
    }

    private static Draft WithLetters(Draft made, RenameLetters letters, bool isFolder)
    {
        string text = made.Text;
        int ending = letters is RenameLetters.FirstBig or RenameLetters.EveryWord ? EndingDot(text, isFolder) : -1;
        var changed = new Draft();
        bool inWord = false;
        bool any = false;
        for (int i = 0; i < text.Length;)
        {
            // Half a character, which a name can hold, stays as it is.
            if (!Rune.TryGetRuneAt(text, i, out Rune rune))
            {
                changed.Add(text.AsSpan(i, 1), made.IsNew(i));
                i++;
                continue;
            }

            // The s of "don't" and the t of "1st" start no word, nor does what follows an accent.
            bool letter = Rune.IsLetterOrDigit(rune) || rune.Value is '\'' or '\u2019' ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
            bool starts = !inWord && Rune.IsLetterOrDigit(rune) && (ending < 0 || i < ending);
            bool big = letters switch
            {
                RenameLetters.AllCapitals => true,
                RenameLetters.FirstBig => starts && !any,
                RenameLetters.EveryWord => starts,
                _ => false,
            };
            string now = (big ? Rune.ToUpperInvariant(rune) : Rune.ToLowerInvariant(rune)).ToString();
            changed.Add(now, made.IsNew(i) || !text.AsSpan(i, rune.Utf16SequenceLength).SequenceEqual(now));
            inWord = letter;
            any |= starts;
            i += rune.Utf16SequenceLength;
        }

        return changed;
    }

    /// <summary>What is wrong with each name, if anything: the side, the file itself, the other new names, then the folder.</summary>
    private static NewName[] Check(IReadOnlyList<FileEntry> files, List<Draft> texts, IReadOnlyCollection<string> folder, bool local)
    {
        StringComparer sameName = local ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var there = new HashSet<string>(folder, StringComparer.Ordinal);
        var leaving = new HashSet<string>(StringComparer.Ordinal);
        var wanted = new Dictionary<string, int>(sameName);
        for (int i = 0; i < files.Count; i++)
        {
            string text = texts[i].Text;
            if (text != files[i].Name)
            {
                _ = leaving.Add(files[i].Name);
                wanted[text] = wanted.GetValueOrDefault(text) + 1;
            }
        }

        var staying = new HashSet<string>(folder.Where(name => !leaving.Contains(name)), sameName);
        var names = new NewName[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            string text = texts[i].Text;
            if (text == files[i].Name)
            {
                names[i] = new NewName(text, [], Stays: true, string.Empty);
                continue;
            }

            string? problem = (local ? FileNames.WindowsProblem(text) : RemoteFiles.NameProblem(text)) ??
                (HasHalf(text) && !HasHalf(files[i].Name) ? "the name has half a character"
                    : !there.Contains(files[i].Name) ? "is no longer there"
                    : wanted[text] > 1 ? "two get this name"
                    : staying.Contains(text) ? Taken
                    : null);
            names[i] = new NewName(text, texts[i].NewParts(), Stays: false, problem ?? string.Empty);
        }

        return names;
    }

    /// <summary>An expression's <c>.</c> can cut an emoji in two, and a server would get another name than the one shown.</summary>
    private static bool HasHalf(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsSurrogate(name[i]) && !(i + 1 < name.Length && char.IsSurrogatePair(name[i], name[++i])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadNumbers(RenameFields fields, out long start, out long step, out int digits, out RenameProblem? problem)
    {
        digits = 0;
        problem = null;
        if (!TryReadWhole(fields.Start, out start) | !TryReadWhole(fields.Step, out step))
        {
            problem = new RenameProblem(RenamePart.Number, "whole numbers only");
        }
        else if (!int.TryParse(fields.Digits.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out digits) || digits is < 1 or > MostDigits)
        {
            problem = new RenameProblem(RenamePart.Number, $"digits: 1 to {MostDigits}");
        }

        return problem is null;
    }

    private static bool TryReadWhole(string text, out long number)
    {
        bool read = int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int whole);
        number = whole;
        return read;
    }

    private static bool TryRead(string text, RenamePart where, out List<Part> parts, out RenameProblem? problem)
    {
        parts = [];
        problem = null;
        var plain = new StringBuilder();
        for (int i = 0; i < text.Length;)
        {
            int end = text[i] == '[' ? CodeEnd(text, i) : i + 1;
            string piece = text[i..end];
            i = end;
            if (piece.Length == 1 && piece != "[")
            {
                _ = plain.Append(piece);
                continue;
            }

            if (piece is "[[]" or "[]]")
            {
                _ = plain.Append(piece[1]);
                continue;
            }

            if (piece[^1] != ']' || ReadCode(piece[1..^1]) is not { } code)
            {
                problem = new RenameProblem(where, $"{FileWords.Visible(piece)} is not a code");
                return false;
            }

            AddPlain(parts, plain);
            parts.Add(code);
        }

        AddPlain(parts, plain);
        return true;

        static void AddPlain(List<Part> parts, StringBuilder plain)
        {
            if (plain.Length > 0)
            {
                parts.Add(new Part(PartKind.Text, plain.ToString()));
                _ = plain.Clear();
            }
        }
    }

    /// <summary>Behind the <c>]</c> of the code that starts here; the end of the text when it has none.</summary>
    private static int CodeEnd(string text, int at)
    {
        ReadOnlySpan<char> rest = text.AsSpan(at);
        if (rest.StartsWith("[[]") || rest.StartsWith("[]]"))
        {
            return at + 3;
        }

        int close = text.IndexOf(']', at);
        return close < 0 ? text.Length : close + 1;
    }

    /// <summary>What stands between the brackets; null when it is no code.</summary>
    private static Part? ReadCode(string code)
    {
        if (code == "C")
        {
            return new Part(PartKind.Number, code);
        }

        if (code.Length > 0 && code[0] is 'N' or 'E')
        {
            PartKind kind = code[0] == 'N' ? PartKind.Name : PartKind.Ending;
            string which = code[1..];
            if (which.Length == 0)
            {
                return new Part(kind, code);
            }

            int dash = which.IndexOf('-', StringComparison.Ordinal);
            if (!TryReadPlace(dash < 0 ? which : which[..dash], out int from))
            {
                return null;
            }

            int to = dash < 0 ? from : int.MaxValue;
            return dash >= 0 && dash < which.Length - 1 && !TryReadPlace(which[(dash + 1)..], out to) || to < from
                ? null
                : new Part(kind, code, from, to);
        }

        return code.Length > 0 && code.All(letter => letter is 'Y' or 'y' or 'M' or 'D' or 'h' or 'm' or 's')
            ? new Part(PartKind.Date, code)
            : null;
    }

    private static bool TryReadPlace(string text, out int place) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out place) && place > 0;

    private enum PartKind
    {
        Text,
        Name,
        Ending,
        Number,
        Date,
    }

    /// <summary>A piece of <c>new name</c> or <c>ending</c>: a code, or the text between two.</summary>
    private sealed record Part(PartKind Kind, string Text, int From = 1, int To = int.MaxValue);

    /// <summary>What the codes read of one file.</summary>
    private sealed class Source
    {
        public Source(FileEntry file, string number)
        {
            IsFolder = file.Kind == FileKind.Folder;
            int dot = EndingDot(file.Name, IsFolder);
            Name = dot < 0 ? file.Name : file.Name[..dot];
            Ending = dot < 0 ? string.Empty : file.Name[(dot + 1)..];
            Number = number;
            Changed = file.Changed == DateTime.MinValue ? null : file.Changed.ToLocalTime();
        }

        public string Name { get; }

        public string Ending { get; }

        public bool IsFolder { get; }

        public string Number { get; }

        public DateTime? Changed { get; }
    }

    /// <summary>A name on its way, which knows of each character whether the old name had it.</summary>
    private sealed class Draft
    {
        private readonly StringBuilder _text = new();
        private readonly List<bool> _new = [];

        public string Text => _text.ToString();

        public int Length => _text.Length;

        public bool IsNew(int at) => _new[at];

        public void Add(ReadOnlySpan<char> text, bool isNew)
        {
            _ = _text.Append(text);
            for (int i = 0; i < text.Length; i++)
            {
                _new.Add(isNew);
            }
        }

        public void Add(Draft other) => Add(other, 0, other.Length);

        public void Add(Draft other, int from, int count)
        {
            _ = _text.Append(other._text, from, count);
            _new.AddRange(other._new.GetRange(from, count));
        }

        public List<(int From, int Count)> NewParts()
        {
            var parts = new List<(int From, int Count)>();
            for (int i = 0; i < _new.Count; i++)
            {
                int from = i;
                while (i < _new.Count && _new[i])
                {
                    i++;
                }

                if (i > from)
                {
                    parts.Add((from, i - from));
                }
            }

            return parts;
        }
    }

    /// <summary>Search and replace, for all the names with one patience.</summary>
    private sealed class Searcher
    {
        private readonly RenameFields _fields;
        private readonly Regex? _expression;
        private readonly TimeSpan _patience;
        private readonly Stopwatch _spent = new();

        public Searcher(RenameFields fields, TimeSpan patience)
        {
            _fields = fields;
            _patience = patience;
            if (fields.Expression)
            {
                _expression = new Regex(
                    fields.Search,
                    RegexOptions.CultureInvariant | (fields.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase),
                    patience);
            }
        }

        public Draft Replace(Draft name)
        {
            string text = name.Text;
            var made = new Draft();
            int at = 0;
            _spent.Start();
            foreach ((int from, int count, string with) in Found(text))
            {
                made.Add(name, at, from - at);
                if (text.AsSpan(from, count).SequenceEqual(with))
                {
                    made.Add(name, from, count);
                }
                else
                {
                    made.Add(with, isNew: true);
                }

                at = from + count;
                if (_fields.OnlyFirst)
                {
                    break;
                }
            }

            _spent.Stop();
            made.Add(name, at, name.Length - at);
            return made;
        }

        private IEnumerable<(int From, int Count, string With)> Found(string text)
        {
            if (_expression is null)
            {
                StringComparison comparison = _fields.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                string search = _fields.Search;
                for (int at = text.IndexOf(search, comparison); at >= 0; at = text.IndexOf(search, at + search.Length, comparison))
                {
                    yield return (at, search.Length, _fields.Replace);
                }

                yield break;
            }

            for (Match match = _expression.Match(text); match.Success; match = match.NextMatch())
            {
                CheckPatience();
                yield return (match.Index, match.Length, match.Result(_fields.Replace));
            }

            CheckPatience();
        }

        /// <summary>The expression's own limit is for one match only.</summary>
        private void CheckPatience()
        {
            if (_spent.Elapsed > _patience)
            {
                throw new RegexMatchTimeoutException();
            }
        }
    }
}
