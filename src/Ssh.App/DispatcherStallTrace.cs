using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// <c>SSH_KEY_TRACE</c>'s <c>stall</c> line: every operation queued at
/// <see cref="DispatcherPriority.Input"/> or lower that waited 200 ms or more
/// before it could first run, with the <c>Ssh.App</c> frame that posted it, so
/// a slow nightly can say how much of its test time goes to stalled UI work and
/// where (nightly 249). Installed only when the key trace is on; a trace that
/// cannot be written never breaks the app.
/// </summary>
public static class DispatcherStallTrace
{
    /// <summary>A wait shorter than this is on time and gets no line.</summary>
    private const long StallMilliseconds = 200;

    /// <summary>
    /// One queued operation: when it could first run, at which priority, and by
    /// which method.
    /// </summary>
    private readonly record struct Pending(long PostedAt, DispatcherPriority Priority, string From);

    /// <summary>
    /// Times each operation this dispatcher queues at <c>Input</c> or lower and
    /// appends a <c>stall</c> line to <paramref name="path"/> for each that
    /// waited long enough. Call once, with the UI dispatcher, before the main
    /// window exists.
    /// </summary>
    public static void Install(Dispatcher dispatcher, string path)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(path);

        // Posted from whichever thread posts, started and aborted on the
        // dispatcher's own thread: the table is the only shared state.
        var pending = new ConcurrentDictionary<DispatcherOperation, Pending>();

        dispatcher.Hooks.OperationPosted += (_, args) =>
        {
            DispatcherOperation operation = args.Operation;
            if (operation.Priority > DispatcherPriority.Input)
            {
                return;
            }

            pending[operation] = new Pending(Environment.TickCount64, operation.Priority, Poster());
        };

        // A timer posts its operation at Inactive and raises it when it comes
        // due, so that raise re-times its wait from the due moment, not from
        // the post; a later raise of an operation already counted keeps its
        // time, so a timer stopped and restarted during a burst cannot hide a
        // real wait. One raised above Input leaves the table, as one posted
        // there never entered it.
        dispatcher.Hooks.OperationPriorityChanged += (_, args) =>
        {
            DispatcherOperation operation = args.Operation;
            if (operation.Priority > DispatcherPriority.Input)
            {
                _ = pending.TryRemove(operation, out Pending _);
                return;
            }

            if (pending.TryGetValue(operation, out Pending entry) &&
                entry.Priority == DispatcherPriority.Inactive)
            {
                pending[operation] = entry with
                {
                    PostedAt = Environment.TickCount64,
                    Priority = operation.Priority,
                };
            }
        };

        dispatcher.Hooks.OperationStarted += (_, args) =>
        {
            if (!pending.TryRemove(args.Operation, out Pending entry))
            {
                return;
            }

            long waited = Environment.TickCount64 - entry.PostedAt;
            if (waited < StallMilliseconds)
            {
                return;
            }

            Append(path, entry.Priority, waited, entry.From);
        };

        // An aborted operation gets no line, and leaves nothing behind.
        dispatcher.Hooks.OperationAborted += (_, args) =>
        {
            _ = pending.TryRemove(args.Operation, out Pending _);
        };
    }

    /// <summary>
    /// The posting frame, as <c>Type.Method</c>, or <c>(framework)</c> when no
    /// <c>Ssh.App</c> frame is on the stack. Nested and compiler-generated
    /// types are named by their outer type, so a lambda says
    /// <c>MainWindow.ShowCurrentQuestion</c>.
    /// </summary>
    private static string Poster()
    {
        foreach (StackFrame frame in new StackTrace(1, false).GetFrames())
        {
            MethodBase? method = frame.GetMethod();
            Type? type = OuterType(method?.DeclaringType);
            if (method is null || type is null || type == typeof(DispatcherStallTrace) || !IsAppType(type))
            {
                continue;
            }

            return type.Name + "." + method.Name;
        }

        return "(framework)";
    }

    /// <summary>The outermost declaring type: a nested or compiler-generated type's outer type.</summary>
    private static Type? OuterType(Type? type)
    {
        while (type?.DeclaringType is { } outer)
        {
            type = outer;
        }

        return type;
    }

    private static bool IsAppType(Type type) =>
        type.Namespace is { } space &&
        (string.Equals(space, "Ssh.App", StringComparison.Ordinal) ||
            space.StartsWith("Ssh.App.", StringComparison.Ordinal));

    /// <summary>One line in the key trace's format; a trace that cannot be written is dropped.</summary>
    private static void Append(string path, DispatcherPriority priority, long waited, string from)
    {
        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} stall priority={priority} waited={waited} from={from}");
        KeyTraceFile.Append(path, line);
    }
}
