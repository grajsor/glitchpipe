using System.IO;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// How many bytes a copy may have on the way, from how fast the connection answers
/// (PLAN.md 7.1). Thread-safe: the copy's thread reports, the reader reads.
/// </summary>
public sealed class CopyPace
{
    public const int Least = 64 * 1024;
    public const int Most = 4 * 1024 * 1024;

    private static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(100);

    /// <summary>What <see cref="PerSecond"/> looks at, in ms.</summary>
    private const int Window = 5000;

    private readonly object _gate = new();
    private int _limit = 128 * 1024;
    private TimeSpan? _fastest;
    private long _since = Environment.TickCount64;
    private long _came;
    private double _before;

    /// <summary>What the line brought a second in the last seconds; 0 before the first byte of this copy.</summary>
    public double PerSecond
    {
        get
        {
            lock (_gate)
            {
                return Environment.TickCount64 - _since > Window ? Speed() : Math.Max(_before, Speed());
            }
        }
    }

    /// <summary>So many bytes of a file came.</summary>
    public void Came(int bytes)
    {
        lock (_gate)
        {
            _came += bytes;
            if (Environment.TickCount64 - _since > Window)
            {
                _before = Speed();
                _came = 0;
                _since = Environment.TickCount64;
            }
        }
    }

    /// <summary>Over the whole window at least: one block alone says nothing about a second.</summary>
    private double Speed() => _came * 1000.0 / Math.Max(Window, Environment.TickCount64 - _since);

    public int Limit
    {
        get
        {
            lock (_gate)
            {
                return _limit;
            }
        }
    }

    /// <summary>One round trip on the same connection.</summary>
    public void Report(TimeSpan answer)
    {
        lock (_gate)
        {
            if (_fastest is not { } fastest || answer < fastest)
            {
                _fastest = answer;
            }

            if (answer > _fastest.Value + Slow)
            {
                _limit = Math.Max(Least, _limit / 2);
            }
            else
            {
                _limit = (int)Math.Min(Most, _limit * 1.5);
            }
        }
    }

    /// <summary>Pings every 100 ms until the token stops: one loop per copy or drag.</summary>
    public void Start(Func<Task<TimeSpan>> ping, CancellationToken stop)
    {
        lock (_gate)
        {
            // How fast the line was at the last copy says nothing about now.
            _since = Environment.TickCount64;
            _came = 0;
            _before = 0;
        }

        _ = LoopAsync(ping, stop);
    }

    private async Task LoopAsync(Func<Task<TimeSpan>> ping, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(100, stop).ConfigureAwait(false);
                Report(await ping().ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // A dead connection ends the copy; the copy itself reports it.
            }
        }
    }
}
