using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// <c>SSH_KEY_TRACE</c>'s <c>ui-load</c> line: once a second, how much of the UI
/// thread went to answering UI Automation calls and to top-level dispatcher
/// operations, so one full nightly can say whether the tests' own queries are
/// what keeps the UI thread busy (nightly 257). Installed only when the key
/// trace is on; a trace that cannot be written never breaks the app.
/// </summary>
internal static class UiLoadTrace
{
    /// <summary>The operations WPF posted to answer UI Automation, until they complete.</summary>
    private static readonly ConcurrentDictionary<DispatcherOperation, byte> AutomationCalls = new();

    // Times are kept in Stopwatch ticks and turned into milliseconds once per
    // second: a single UI Automation call is usually well under a millisecond,
    // and truncating each one would report zero for thousands of them.
    private static long _uiaCalls;
    private static long _uiaTicks;
    private static long _uiTicks;

    private static string? _path;
    private static Timer? _timer;

    /// <summary>
    /// Starts counting: a UI Automation call is a <c>Send</c> operation posted
    /// from another thread by WPF's Automation namespaces, timed like any other
    /// operation; <c>ui-ms</c> is the time spent in top-level operations (raw
    /// window messages are not counted). Call once, with the UI dispatcher.
    /// </summary>
    public static void Install(Dispatcher dispatcher, string path)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(path);

        // Posted from the automation thread; started, completed and aborted on
        // the dispatcher's thread. Cross-thread state is only the table.
        dispatcher.Hooks.OperationPosted += (_, args) =>
        {
            DispatcherOperation operation = args.Operation;
            if (operation.Priority != DispatcherPriority.Send || Thread.CurrentThread == dispatcher.Thread)
            {
                return;
            }

            // Nothing else walks a stack: only a Send operation posted from
            // another thread can be UI Automation.
            if (PostsFromAutomation())
            {
                AutomationCalls[operation] = 0;
            }
        };

        // Timing is UI thread only: a start and its completion cannot overlap
        // each other, and an operation that runs inside another is nested.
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
            // The remembered entry goes first: a completion the start hook did
            // not see (it cannot, both are subscribed together) still leaves
            // nothing behind in the table.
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
    /// The posting stack of a <c>Send</c> operation from another thread: WPF's
    /// Automation namespaces answer a UI Automation request by invoking onto the
    /// UI thread, so one of their frames is on the stack.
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

    /// <summary>Stopwatch ticks as whole milliseconds (the total, not each call).</summary>
    private static long ToMilliseconds(long ticks) => ticks * 1000 / Stopwatch.Frequency;

    /// <summary>Once a second: swap the counters to zero and write the line when any was non-zero.</summary>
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
            $"{DateTime.Now:O} ui-load uia-calls={calls} uia-ms={uiaMilliseconds} ui-ms={uiMilliseconds}");
        try
        {
            File.AppendAllText(path, line + "\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
