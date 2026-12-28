using System.Text;

namespace Ssh.App;

/// <summary><c>File</c> is which file of the window it is.</summary>
internal sealed class Renaming(int file, string from, string to)
{
    public int File { get; } = file;

    public string From { get; } = from;

    public string To { get; } = to;

    /// <summary>The file's name now.</summary>
    public string Now { get; set; } = from;

    /// <summary>The file may have this name: the connection was lost before the answer. Else null.</summary>
    public string? MayBe { get; set; }

    /// <summary>Why it was not renamed. Empty when it was, and when it was not reached.</summary>
    public string Problem { get; set; } = string.Empty;

    /// <summary>The renaming stopped before this one. False for one that already had its new name.</summary>
    public bool NotReached => Now == From && Now != To && Problem.Length == 0;
}

/// <summary>
/// Renames many files in one folder (PLAN.md 7.1). A name still taken is freed first; names in a circle go by way of a
/// temporary name, all or none. The side refuses an existing name, so nothing is ever replaced.
/// </summary>
internal sealed class ManyRenames(IFileSide side, string folder, Func<Exception, bool> isGone, CancellationToken stop)
{
    private int _done;

    /// <summary>Names dealt with so far; read while it runs.</summary>
    public int Done => Volatile.Read(ref _done);

    /// <summary>Lost connection: nothing more was tried.</summary>
    public bool Lost { get; private set; }

    public async Task RunAsync(IReadOnlyList<Renaming> all)
    {
        // Who holds each name now.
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
            // Each holds the name that the one before it gets.
            var line = new List<Renaming>();
            var inLine = new HashSet<Renaming>();
            Renaming? next = first;
            while (next is not null && left.Contains(next) && inLine.Add(next))
            {
                line.Add(next);
                next = holders.GetValueOrDefault(next.To);
            }

            // A name that only changes case is not in its own way.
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
    /// The first steps aside, the others move up from the last, and it takes the name then free. If one fails, the
    /// moved ones go back, or the first could not have its old name again.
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
            // Stopped: go back or finish, whichever is shorter.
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

    /// <summary>Tried even without a connection, as only one answer may have been lost.</summary>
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
            // Without a connection it is unknown whether the last rename happened.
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
            // Only this name fails; the others go on.
            if (isGone(ex))
            {
                // Keep the first unanswered name: if the server gave it, later requests used a name already gone.
                Lost = true;
                one.MayBe ??= name;
            }

            one.Problem = Lost ? $"connection lost, it may be called {name} now" : ex.Message;
            return false;
        }
    }

    /// <summary>A free temporary name that keeps the old one, for whoever finds it if this PC goes off.</summary>
    private static string Aside(string name)
    {
        string mark = $"renaming-{Random.Shared.Next():x8}";
        string aside = $"{name}.{mark}";
        return Encoding.UTF8.GetByteCount(aside) <= 255 ? aside : mark;
    }
}
