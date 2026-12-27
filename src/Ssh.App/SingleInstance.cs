using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace Ssh.App;

/// <summary>
/// One window per user session (PLAN.md 7): a named mutex says whether this is
/// the first copy, and a named pipe hands a second start's arguments to the
/// first. <c>SSH_INSTANCE_NAME</c> names the pair (default <c>main</c>), so
/// tests and a second profile do not collide.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string NameVariable = "SSH_INSTANCE_NAME";

    private readonly Mutex? _mutex;
    private readonly string _pipeName;
    private CancellationTokenSource? _stop;
    private Thread? _listener;
    private volatile bool _isFirst;

    /// <summary>The listener thread took the mutex (a mutex is released only by the thread that owns it).</summary>
    private volatile bool _listenerOwnsLock;

    /// <summary>A handoff's line is capped: a stalled or huge one cannot hold the listener.</summary>
    private const int MaxHandoff = 64 * 1024;

    public SingleInstance(string? name = null)
    {
        string instance = string.IsNullOrWhiteSpace(name) ? DefaultName() : name.Trim();
        _pipeName = PipeName(instance);
        try
        {
            _mutex = new Mutex(initiallyOwned: true, @"Local\shh-" + instance, out bool created);
            IsFirst = created;
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated copy already made it: this one is not the first. That
            // copy's pipe takes nothing from it, and it opens its own window (vetting B-5).
            _mutex = null;
            IsFirst = false;
        }
    }

    /// <summary>
    /// True for the copy that owns the mutex; a second copy hands over and exits,
    /// or, when it did not hand over, becomes first once the holder ends (<see cref="Listen"/>).
    /// </summary>
    public bool IsFirst
    {
        get => _isFirst;
        private set => _isFirst = value;
    }

    /// <summary>
    /// The restart after an update (PLAN.md Updates): waits for the closing
    /// copy to exit and release the mutex, so this copy never hands its
    /// arguments to a window that is going away. True once it owns the mutex.
    /// </summary>
    public bool WaitToBeFirst(TimeSpan timeout)
    {
        if (IsFirst || _mutex is null)
        {
            return IsFirst;
        }

        try
        {
            IsFirst = _mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            // The old copy ended without releasing it: this copy owns it now.
            IsFirst = true;
        }

        return IsFirst;
    }

    /// <summary>
    /// Whether this start hands its arguments to the running copy: a start that
    /// is not first, unless it is the update restart (which never hands itself
    /// to the closing window, PLAN.md Updates).
    /// </summary>
    public static bool HandsOver(bool isFirst, IReadOnlyList<string> args) =>
        !isFirst && !CommandLine.Switches(args).Contains("--after-update", StringComparer.Ordinal);

    /// <summary>
    /// The handoff pipe's name. Pipe names are machine-wide, unlike the
    /// <c>Local\</c> mutex, so the Windows session is part of it: the same
    /// user's app in another session (an Anode seat, a second RDP login)
    /// keeps its own pipe and never hands its arguments to this window.
    /// </summary>
    public static string PipeName(string instance) =>
        $"shh-{System.Diagnostics.Process.GetCurrentProcess().SessionId}-{instance}";

    /// <summary>
    /// The instance's name: <c>SSH_INSTANCE_NAME</c> when set (tests), else
    /// one per exe file, so two builds in different folders (a stable one and
    /// a test build) each keep their own window, while a second start of the
    /// same exe (its jump list, its pinned icon) hands over (the user,
    /// 2026-12-03).
    /// </summary>
    public static string DefaultName() =>
        Environment.GetEnvironmentVariable(NameVariable) is { Length: > 0 } name
            ? name.Trim()
            : ThisExe;

    /// <summary>This exe's own <see cref="NameForExe"/>.</summary>
    internal static string ThisExe => NameForExe(Environment.ProcessPath ?? "ssh");

    /// <summary>A short, stable name for an exe path, ignoring case.</summary>
    public static string NameForExe(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        return "exe-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private int _iterations;

    /// <summary>Test seam: how many times the listener's loop ran (vetting M-23).</summary>
    internal int Iterations => Volatile.Read(ref _iterations);

    /// <summary>
    /// Starts the pipe listener on a background thread; the callback runs there and says whether
    /// there is a window for the arguments (none once the last one has closed).
    /// On a copy that is not first, the thread first waits for the mutex (the
    /// holder ending), then listens; an elevated holder's lock cannot be waited for.
    /// </summary>
    public void Listen(Func<string[], bool> onArguments)
    {
        ArgumentNullException.ThrowIfNull(onArguments);
        if (!IsFirst && _mutex is null)
        {
            return;
        }

        bool waitForLock = !IsFirst;
        _iterations = 0;
        _stop = new CancellationTokenSource();
        _listener = new Thread(() =>
        {
            try
            {
                if (waitForLock && !TakeLock())
                {
                    return;
                }

                ListenLoop(onArguments);
            }
            finally
            {
                if (_listenerOwnsLock)
                {
                    try
                    {
                        _mutex!.ReleaseMutex();
                    }
                    catch (Exception ex) when (ex is ApplicationException or ObjectDisposedException)
                    {
                        // Already released or disposed: nothing to give back.
                    }
                }
            }
        })
        {
            IsBackground = true,
            Name = "shh single instance",
        };
        _listener.Start();
    }

    /// <summary>On the listener thread: waits for the mutex or the stop; true once this thread owns the mutex.</summary>
    private bool TakeLock()
    {
        try
        {
            if (WaitHandle.WaitAny([_mutex!, _stop!.Token.WaitHandle]) != 0)
            {
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
            // The holder ended without releasing it: this thread owns it now.
        }

        _listenerOwnsLock = true;
        IsFirst = true;
        return true;
    }

    private void ListenLoop(Func<string[], bool> onArguments)
    {
        while (!_stop!.IsCancellationRequested)
        {
            // A test seam: a spinning listener repeats this loop thousands of
            // times in a second; a waiting one a handful (vetting M-23).
            _ = Interlocked.Increment(ref _iterations);
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                server.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();

                // A client that connects and stalls must not block the one
                // pipe instance for good (vetting B-5): a 5 s read, capped.
                using var reader = new StreamReader(server);
                using var read = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                read.CancelAfter(TimeSpan.FromSeconds(5));
                char[] buffer = new char[MaxHandoff];
                int length = 0;
                int got;
                do
                {
                    got = reader.ReadAsync(buffer.AsMemory(length), read.Token).AsTask().GetAwaiter().GetResult();
                    length += got;
                }
                while (got > 0 && length < MaxHandoff && buffer[length - 1] != '\n');

                if (length > 0 &&
                    JsonSerializer.Deserialize<string[]>(new string(buffer, 0, length)) is { } args &&
                    Deliver(onArguments, args))
                {
                    server.WriteByte(1); // taken; a pipe that ends without it sends the other start on its own way
                }
            }
            catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
            {
                // A client that never sent its line: listen again shortly.
                if (_stop.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500)))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The client went away, or the pipe could not be made
                // (another owner's process holds the name): wait a moment
                // rather than spin, then listen again (vetting B-5).
                if (_stop.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500)))
                {
                    break;
                }
            }
            catch (JsonException)
            {
                // A malformed handoff is ignored; without an answer the other start opens its own window.
            }
        }
    }

    /// <summary>
    /// Sends this start's arguments to the running copy; false when none answers, or it is closing
    /// and has no window for them. One that is only busy has them, and is not waited for longer than ten seconds.
    /// </summary>
    public static bool TrySend(IReadOnlyList<string> args, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            using var client = new NamedPipeClientStream(
                ".", PipeName(DefaultName()), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect((int)timeout.TotalMilliseconds);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(JsonSerializer.Serialize(args));
            using var busy = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                return client.ReadAsync(new byte[1], busy.Token).AsTask().GetAwaiter().GetResult() == 1;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Hands the arguments on without the null elements a broken or crafted
    /// sender can put in the array, and never lets a throw from the window end
    /// the listener (vetting B-5).
    /// </summary>
    private static bool Deliver(Func<string[], bool> onArguments, string[] args)
    {
        try
        {
            return onArguments(args.OfType<string>().ToArray());
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or InvalidOperationException or IOException or ObjectDisposedException or InvalidCastException)
        {
            // A handoff the window cannot use is dropped, and the next one is
            // listened for.
            return true;
        }
    }

    public void Dispose()
    {
        _stop?.Cancel();
        _listener?.Join(TimeSpan.FromSeconds(1));
        if (IsFirst && !_listenerOwnsLock && _mutex is { } mutex)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // The mutex was never owned (a listener failure); nothing to release.
            }
        }

        _mutex?.Dispose();
        _stop?.Dispose();
    }
}
