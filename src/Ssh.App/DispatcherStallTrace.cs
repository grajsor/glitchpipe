using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>
/// <c>SSH_KEY_TRACE</c>'s <c>stall</c> lines: operations at <see cref="DispatcherPriority.Input"/> or lower that waited
/// 200 ms or more to first run, with the posting <c>Ssh.App</c> method. Only with the key trace; a failed write never
/// breaks the app.
/// </summary>
public static class DispatcherStallTrace
{
    /// <summary>A shorter wait gets no line.</summary>
    private const long StallMilliseconds = 200;

    /// <summary><c>PostedAt</c> is when the operation could first run.</summary>
    private readonly record struct Pending(long PostedAt, DispatcherPriority Priority, string From);

    /// <summary>
    /// Starts the trace, written to <paramref name="path"/>. Call once, with the UI dispatcher, before the main window
    /// exists.
    /// </summary>
    public static void Install(Dispatcher dispatcher, string path)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(path);

        // Any thread may post; start and abort run on the dispatcher's own thread. The table is the only shared state.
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

        // A timer posts at Inactive and raises when due, so the wait counts from the raise. Later raises keep that
        // time, so a restarted timer cannot hide a real wait. Raised above Input it leaves the table; posted there it
        // never enters.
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

        dispatcher.Hooks.OperationAborted += (_, args) =>
        {
            _ = pending.TryRemove(args.Operation, out Pending _);
        };
    }

    /// <summary>
    /// The method that posted, as <c>Type.Method</c>, or <c>(framework)</c> when no <c>Ssh.App</c> frame is on the
    /// stack. Nested and compiler-generated types get their outer type's name, so a lambda says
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

    /// <summary>A line in the key trace's format.</summary>
    private static void Append(string path, DispatcherPriority priority, long waited, string from)
    {
        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} stall priority={priority} waited={waited} from={from}");
        KeyTraceFile.Append(path, line);
    }
}
