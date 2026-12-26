using System.Text;

namespace Ssh.App;

/// <summary>One name to change: which file of the window it is, its name, and the one it gets.</summary>
internal sealed class Renaming(int file, string from, string to)
{
    public int File { get; } = file;

    public string From { get; } = from;

    public string To { get; } = to;

    /// <summary>The name the file has now, whatever happened.</summary>
    public string Now { get; set; } = from;

    /// <summary>The name it was asked to get when the connection was lost: it may have it, only the answer never came. Else null.</summary>
    public string? MayBe { get; set; }

    /// <summary>Why it does not have its new name; empty when it has, and when it was not reached.</summary>
    public string Problem { get; set; } = string.Empty;

    /// <summary>Neither renamed nor refused: the renaming was stopped before it. Not one that had its name already.</summary>
    public bool NotReached => Now == From && Now != To && Problem.Length == 0;
}

/// <summary>
/// Changes many names in one folder (PLAN.md 7.1), one after the other. A name that
/// another file still has is freed first; names that go round in a circle do so by way
/// of a name of its own, all of them or none. The side itself refuses a name that is
/// there, so nothing is replaced whatever comes into the folder meanwhile.
/// </summary>
internal sealed class ManyRenames(IFileSide side, string folder, Func<Exception, bool> isGone, CancellationToken stop)
{
    private int _done;

    /// <summary>How many names it is through with; read while it runs.</summary>
    public int Done => Volatile.Read(ref _done);

    /// <summary>The connection was lost: nothing after that was tried.</summary>
    public bool Lost { get; private set; }

    public async Task RunAsync(IReadOnlyList<Renaming> all)
    {
        // Who has a name now, compared as the side compares names.
        var holders = new Dictionary<string, Renaming>(
            all.Count,
            side is LocalFiles ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (Renaming one in all)
        {
            _ = holders.TryAdd(one.From, one);
        }

        var left = new HashSet<Renaming>(all);
        foreach (Renaming first in all)
        {
            // Those that have to go first: each holds the name the one before it gets.
            var line = new List<Renaming>();
            var inLine = new HashSet<Renaming>();
            Renaming? next = first;
            while (next is not null && left.Contains(next) && inLine.Add(next))
            {
                line.Add(next);
                next = holders.GetValueOrDefault(next.To);
            }

            // Its own old name, in other letters, is not in the way.
            bool circle = line.Count > 1 && next == first;
            if (circle && !stop.IsCancellationRequested)
            {
                await GoRoundAsync(line).ConfigureAwait(false);
            }

            for (int i = line.Count - 1; i >= 0 && !circle && !Lost && !stop.IsCancellationRequested; i--)
            {
                _ = await RenameAsync(line[i], line[i].To).ConfigureAwait(false);
                _ = Interlocked.Increment(ref _done);
            }

            if (Lost || stop.IsCancellationRequested)
            {
                return;
            }

            left.ExceptWith(line);
        }
    }

    /// <summary>
    /// The first one steps aside, the others move up from the last, and it takes the name
    /// that is free then. When one of them fails, those that moved go back, or the first
    /// one could not have its old name again.
    /// </summary>
    private async Task GoRoundAsync(List<Renaming> circle)
    {
        int before = _done;
        Renaming first = circle[0];
        Renaming? failed = null;
        int at = circle.Count;
        if (!await RenameAsync(first, Aside(first.From)).ConfigureAwait(false))
        {
            failed = first;
        }

        while (failed is null && --at > 0)
        {
            // Stopped: it goes back or on, whichever is less.
            int moved = circle.Count - 1 - at;
            if (stop.IsCancellationRequested && moved * 2 < circle.Count)
            {
                break;
            }

            if (await RenameAsync(circle[at], circle[at].To).ConfigureAwait(false))
            {
                _ = Interlocked.Increment(ref _done);
            }
            else
            {
                failed = circle[at];
            }
        }

        if (failed is null && at == 0 && !await RenameAsync(first, first.To).ConfigureAwait(false))
        {
            failed = first;
        }

        if (first.Now != first.To)
        {
            await GoBackAsync(circle, at + 1, failed).ConfigureAwait(false);
        }

        _ = Interlocked.Exchange(ref _done, before + circle.Count);
    }

    /// <summary>Also without a connection: what it lost may have been one answer.</summary>
    private async Task GoBackAsync(List<Renaming> circle, int from, Renaming? failed)
    {
        Renaming first = circle[0];
        string why = failed?.Problem ?? string.Empty;
        for (int i = from; i < circle.Count; i++)
        {
            if (!await RenameAsync(circle[i], circle[i].From).ConfigureAwait(false))
            {
                break;
            }
        }

        if (first.Now != first.From && !await RenameAsync(first, first.From).ConfigureAwait(false))
        {
            // Without a connection it is not known whether the last answer was a yes.
            first.Problem = Lost
                ? $"connection lost, it is called {first.Now} or {(failed == first ? first.To : first.From)} now"
                : $"is called {first.Now} now: {(why.Length > 0 ? why : first.Problem)}";
        }

        foreach (Renaming one in circle)
        {
            if (one.Now == one.To)
            {
                // It could not go back: it has the name it was to get.
                one.Problem = string.Empty;
            }
            else if (one.Now == one.From)
            {
                one.Problem = one == failed ? why
                    : failed is null || Lost ? string.Empty
                    : $"not renamed: {failed.From} is in the way";
            }
        }
    }

    private async Task<bool> RenameAsync(Renaming one, string name)
    {
        try
        {
            await side.RenameAsync(folder, one.Now, name).ConfigureAwait(false);
            one.Now = name;
            one.MayBe = null;
            one.Problem = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            // Whatever it is, it is this name's, and the others go on.
            if (isGone(ex))
            {
                // The first name without an answer counts: had the server given it, whatever was asked after that was for a name no longer there.
                Lost = true;
                one.MayBe ??= name;
            }

            one.Problem = Lost ? $"connection lost, it may be called {name} now" : ex.Message;
            return false;
        }
    }

    /// <summary>A name nothing has, with the old one in it for whoever finds it should this PC go off meanwhile.</summary>
    private static string Aside(string name)
    {
        string mark = $"renaming-{Random.Shared.Next():x8}";
        string aside = $"{name}.{mark}";
        return Encoding.UTF8.GetByteCount(aside) <= 255 ? aside : mark;
    }
}
