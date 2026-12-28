using System.Threading;

namespace Ssh.App;

/// <summary>
/// A byte limit for input that waits to be written. A write over the limit is refused, not queued. <see cref="Full"/>
/// is raised once, and again only after the backlog has drained below half.
/// </summary>
public sealed class InputBacklog(int limit)
{
    private int _bytes;
    private int _full;

    public int Limit { get; } = limit;

    public int Bytes => Volatile.Read(ref _bytes);

    public event Action? Full;

    public bool TryReserve(int count)
    {
        if (count <= 0)
        {
            return true;
        }

        int total = Interlocked.Add(ref _bytes, count);
        if (total <= Limit)
        {
            return true;
        }

        _ = Interlocked.Add(ref _bytes, -count);
        if (Interlocked.Exchange(ref _full, 1) == 0)
        {
            Full?.Invoke();
        }

        return false;
    }

    public void Release(int count)
    {
        if (count <= 0)
        {
            return;
        }

        int total = Interlocked.Add(ref _bytes, -count);
        if (total < Limit / 2)
        {
            Volatile.Write(ref _full, 0);
        }
    }
}
