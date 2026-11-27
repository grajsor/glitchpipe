using System.Threading;

namespace Ssh.App;

/// <summary>
/// A byte budget for input waiting to be written. A write over the budget is
/// refused rather than queued; the full event is raised once until the backlog
/// drains below half its limit, then a later overflow raises it again.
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
