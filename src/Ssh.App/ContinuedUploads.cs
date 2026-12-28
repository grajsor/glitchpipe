namespace Ssh.App;

/// <summary>An upload that the connection cut: what identifies its file and part again, and where to go on.</summary>
/// <param name="ChangeTime">Windows' own time of the file's last change (<see cref="LocalCopy.ChangeTimeOf"/>); 0 on a
/// drive that has none.</param>
/// <param name="From">The part is whole up to here, and the next upload goes on here.</param>
/// <param name="Confirmed">The server has confirmed bytes up to here, so the part is no shorter.</param>
/// <param name="Sent">No byte after this was sent, so the part is no longer.</param>
/// <param name="Made">When the part was made, by the server's clock.</param>
/// <param name="MadeAt">Right before that, by this PC's clock (<see cref="Environment.TickCount64"/>).</param>
/// <param name="Written">The latest its last byte can have been written, by the server's clock. A later write is
/// another copy's.</param>
/// <param name="Accessed">The part's access time, which a write leaves alone. It is from when the part was made, or
/// when this app last read it.</param>
/// <param name="Owner">The part's owner there.</param>
/// <param name="Replaces">The part was made to replace a file, and has that file's permissions.</param>
internal sealed record CutUpload(
    long Size, DateTime Changed, long ChangeTime, long From, long Confirmed, long Sent, DateTime Made, long MadeAt, DateTime Written, DateTime Accessed, int Owner, bool Replaces);

/// <summary>
/// Cut uploads with a part on the server, to be continued (PLAN.md 7.1). Each file tab has one list, which outlives the
/// queues a reconnect replaces.
/// </summary>
public sealed class ContinuedUploads
{
    private readonly object _gate = new();

    private readonly Dictionary<string, CutUpload> _cut = new(StringComparer.Ordinal);

    /// <summary>The tab that holds the cut part at a place. A part that another tab makes there is not the one that was cut.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ContinuedUploads> s_left = new(StringComparer.Ordinal);

    internal void Remember(string account, string place, CutUpload upload)
    {
        lock (_gate)
        {
            _cut[place] = upload;
        }

        s_left[$"{account} {place}"] = this;
    }

    /// <summary>The place now holds another part, or this one is being written on, so nobody continues what was cut.</summary>
    internal void Forget(string account, string place)
    {
        Remove(place);
        if (s_left.TryRemove($"{account} {place}", out ContinuedUploads? other))
        {
            other.Remove(place);
        }
    }

    private void Remove(string place)
    {
        lock (_gate)
        {
            _cut.Remove(place);
        }
    }

    internal bool TryGet(string place, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CutUpload? upload)
    {
        lock (_gate)
        {
            return _cut.TryGetValue(place, out upload);
        }
    }

    /// <summary>
    /// Server files that a copy began to write in place and did not finish, so they are newer than whole ones but half
    /// (PLAN.md 7.1).
    /// </summary>
    /// <remarks>Folder links are resolved and case is ignored: a mark only stops a file counting as whole, so one too
    /// many on a case-sensitive server costs nothing.</remarks>
    private readonly HashSet<string> _half = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nearly always false: then nobody has to ask the server where folder links lead.</summary>
    internal bool HasHalf
    {
        get
        {
            lock (_gate)
            {
                return _half.Count > 0;
            }
        }
    }

    internal void MarkHalf(string path)
    {
        lock (_gate)
        {
            _half.Add(path);
        }
    }

    /// <summary>The file was written whole or never touched, or it is gone. Everything below it is unmarked too.</summary>
    internal void MarkWhole(string path)
    {
        lock (_gate)
        {
            _half.RemoveWhere(half => IsAtOrBelow(half, path));
        }
    }

    /// <summary>A server file was copied from <c>source</c> to <c>path</c>: the copy of a half file is half too.</summary>
    internal void MarkLike(string source, string path)
    {
        lock (_gate)
        {
            if (_half.Contains(source))
            {
                _half.Add(path);
            }
            else
            {
                _half.Remove(path);
            }
        }
    }

    /// <summary>
    /// A server file or folder was renamed. The marks at and below the old path move with it, and replace any left at
    /// the new one.
    /// </summary>
    internal void MoveMarks(string from, string to)
    {
        lock (_gate)
        {
            List<string> moving = [.. _half.Where(path => IsAtOrBelow(path, from))];
            _half.RemoveWhere(path => IsAtOrBelow(path, from) || IsAtOrBelow(path, to));
            _half.UnionWith(moving.Select(path => to + path[from.Length..]));
        }
    }

    private static bool IsAtOrBelow(string path, string top) =>
        path.StartsWith(top, StringComparison.OrdinalIgnoreCase) && (path.Length == top.Length || path[top.Length] == '/');

    internal bool IsHalf(string path)
    {
        lock (_gate)
        {
            return _half.Contains(path);
        }
    }
}
