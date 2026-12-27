namespace Ssh.App;

/// <summary>An upload that the connection cut: what tells its file and its part again, and where to go on.</summary>
/// <param name="ChangeTime">Windows' own time of the file's last change (<see cref="LocalCopy.ChangeTimeOf"/>); 0 on a drive that has none.</param>
/// <param name="From">All of the part before it has arrived: the next upload goes on here.</param>
/// <param name="Confirmed">The server has confirmed bytes up to here, so the part is no shorter.</param>
/// <param name="Sent">No byte after it was sent, so the part is no longer.</param>
/// <param name="Made">When the part was made, by the server's clock.</param>
/// <param name="MadeAt">Right before that, by this PC's (<see cref="Environment.TickCount64"/>).</param>
/// <param name="Written">When its last byte can have been written, by the server's clock: one written later is another copy's.</param>
/// <param name="Accessed">The part's access time, which a write leaves alone: that of when it was made, or of when this app last read it.</param>
/// <param name="Owner">The part's owner there.</param>
/// <param name="Replaces">It was made to replace a file, with that one's permissions.</param>
internal sealed record CutUpload(
    long Size, DateTime Changed, long ChangeTime, long From, long Confirmed, long Sent, DateTime Made, long MadeAt, DateTime Written, DateTime Accessed, int Owner, bool Replaces);

/// <summary>
/// The uploads that the connection cut and that left a part on the server, so that the next upload of
/// that file to that place continues it (PLAN.md 7.1, 2026-12-10). One list belongs to a file tab and
/// outlives its queues, which a reconnect replaces.
/// </summary>
public sealed class ContinuedUploads
{
    private readonly object _gate = new();

    /// <summary>By the place there.</summary>
    private readonly Dictionary<string, CutUpload> _cut = new(StringComparer.Ordinal);

    /// <summary>
    /// The tab whose cut part lies at a place, by the account and the place: a place has one part, and one that another
    /// tab makes there is not the one that was cut.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ContinuedUploads> s_left = new(StringComparer.Ordinal);

    internal void Remember(string account, string place, CutUpload upload)
    {
        lock (_gate)
        {
            _cut[place] = upload;
        }

        s_left[$"{account} {place}"] = this;
    }

    /// <summary>What lies at the place from now on is another part, or the same one written on: nobody goes on with what was cut.</summary>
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

    /// <summary>The upload to that place, when it was cut and its part is still to be continued.</summary>
    internal bool TryGet(string place, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CutUpload? upload)
    {
        lock (_gate)
        {
            return _cut.TryGetValue(place, out upload);
        }
    }

    /// <summary>Server files a copy began to write in place and did not finish: newer than the whole ones, and not whole (PLAN.md 7.1).</summary>
    /// <remarks>
    /// By the folder with every link resolved, and in any case: a mark only keeps a file from being taken for whole, so
    /// one too many on a server that tells <c>A</c> from <c>a</c> costs nothing.
    /// </remarks>
    private readonly HashSet<string> _half = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False nearly always: then nobody has to ask the server where a folder's links lead.</summary>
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

    /// <summary>A copy has written the file whole or never touched it, or it is gone, with all that was below it.</summary>
    internal void MarkWhole(string path)
    {
        lock (_gate)
        {
            _half.RemoveWhere(half => IsAtOrBelow(half, path));
        }
    }

    /// <summary>A server file was copied from this one: half a file is half there too.</summary>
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
    /// A server file or folder was renamed: the marks at and below its old path go with it, and replace any that were
    /// left at the new one.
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
