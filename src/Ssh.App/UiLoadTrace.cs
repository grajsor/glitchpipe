using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// <c>SSH_KEY_TRACE</c>'s <c>ui-load</c> line: each second, UI thread time spent on UI Automation calls and top-level
/// operations, to show whether tests' queries keep it busy. Only with the key trace; a failed write never breaks the
/// app.
/// </summary>
internal static class UiLoadTrace
{
    /// <summary>The operations WPF posted to answer UI Automation, until they complete or are aborted.</summary>
    private static readonly ConcurrentDictionary<DispatcherOperation, byte> AutomationCalls = new();

    // Times are kept in Stopwatch ticks and made into milliseconds once a second. A UI Automation call usually takes
    // well under a millisecond, so truncating each one would report zero for thousands of them.
    private static long _uiaCalls;
    private static long _uiaTicks;
    private static long _uiTicks;

    private static string? _path;
    private static Timer? _timer;

    /// <summary>
    /// Starts counting. A UI Automation call is a <c>Send</c> operation posted from another thread by WPF's Automation
    /// namespaces. <c>ui-ms</c> is time in top-level operations, not raw window messages. Call once, with the UI
    /// dispatcher.
    /// </summary>
    public static void Install(Dispatcher dispatcher, string path)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(path);

        // Posted runs on the automation thread; started, completed and aborted run on the dispatcher's. Only
        // AutomationCalls is shared between threads.
        dispatcher.Hooks.OperationPosted += (_, args) =>
        {
            DispatcherOperation operation = args.Operation;
            if (operation.Priority != DispatcherPriority.Send || Thread.CurrentThread == dispatcher.Thread)
            {
                return;
            }

            // Only a Send operation posted from another thread can be UI Automation, so no other operation has its
            // stack walked.
            if (PostsFromAutomation())
            {
                AutomationCalls[operation] = 0;
            }
        };

        // Timing runs on the UI thread only, so an operation that starts before another has completed runs inside it.
        var started = new Dictionary<DispatcherOperation, (long At, bool Top)>();
        int depth = 0;

        dispatcher.Hooks.OperationStarted += (_, args) =>
        {
            started[args.Operation] = (Stopwatch.GetTimestamp(), depth == 0);
            depth++;
        };

        dispatcher.Hooks.OperationCompleted += (_, args) =>
        {
            DispatcherOperation operation = args.Operation;
            // Removed before the check below, so that even a completion whose start was not seen leaves nothing in the
            // table. That cannot happen, as both hooks are added together.
            bool automation = AutomationCalls.TryRemove(operation, out byte _);
            if (!started.Remove(operation, out (long At, bool Top) entry))
            {
                return;
            }

            depth = Math.Max(0, depth - 1);
            long elapsed = Stopwatch.GetTimestamp() - entry.At;
            if (automation)
            {
                Interlocked.Add(ref _uiaTicks, elapsed);
                Interlocked.Increment(ref _uiaCalls);
            }

            if (entry.Top)
            {
                Interlocked.Add(ref _uiTicks, elapsed);
            }
        };

        // An aborted operation never ran: no time, and nothing left behind.
        dispatcher.Hooks.OperationAborted += (_, args) =>
        {
            if (started.Remove(args.Operation))
            {
                depth = Math.Max(0, depth - 1);
            }

            _ = AutomationCalls.TryRemove(args.Operation, out byte _);
        };

        _path = path;
        _timer = new Timer(_ => Tick(), null, 1000, 1000);
        dispatcher.ShutdownStarted += (_, _) =>
        {
            _timer?.Dispose();
            _timer = null;
        };
    }

    /// <summary>
    /// Whether WPF's Automation namespaces are on the stack that posts a <c>Send</c> operation: they answer a UI
    /// Automation request by invoking onto the UI thread.
    /// </summary>
    private static bool PostsFromAutomation()
    {
        foreach (StackFrame frame in new StackTrace(false).GetFrames())
        {
            string? space = frame.GetMethod()?.DeclaringType?.Namespace;
            if (space is not null &&
                (space.StartsWith("MS.Internal.Automation", StringComparison.Ordinal) ||
                    space.StartsWith("System.Windows.Automation", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Stopwatch ticks as whole milliseconds; use on a total, not on each call.</summary>
    private static long ToMilliseconds(long ticks) => ticks * 1000 / Stopwatch.Frequency;

    /// <summary>Once a second: takes the counters, sets them to zero and writes the line if any was above zero.</summary>
    private static void Tick()
    {
        long calls = Interlocked.Exchange(ref _uiaCalls, 0);
        long uiaMilliseconds = ToMilliseconds(Interlocked.Exchange(ref _uiaTicks, 0));
        long uiMilliseconds = ToMilliseconds(Interlocked.Exchange(ref _uiTicks, 0));
        if (calls == 0 && uiaMilliseconds == 0 && uiMilliseconds == 0)
        {
            return;
        }

        string? path = _path;
        if (path is null)
        {
            return;
        }

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} ui-load uia-calls={calls} uia-ms={uiaMilliseconds} ui-ms={uiMilliseconds} gen2={GC.CollectionCount(2)}");
        KeyTraceFile.Append(path, line);
    }
}
