using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace Ssh.App;

/// <summary>
/// One window per user session (PLAN.md 7): a named mutex says whether this is the first copy, and a named pipe hands a
/// second start's arguments to the first. The names come from the exe's path, or from <c>SSH_INSTANCE_NAME</c>, so that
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

    /// <summary>Only the owning thread can release it.</summary>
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
            // Made by an elevated copy, whose pipe refuses us: this one is not first and opens its own window.
            _mutex = null;
            IsFirst = false;
        }
    }

    /// <summary>True for the mutex owner. A copy that did not hand over becomes it when the holder ends (<see cref="Listen"/>).</summary>
    public bool IsFirst
    {
        get => _isFirst;
        private set => _isFirst = value;
    }

    /// <summary>
    /// After an update (PLAN.md Updates): waits out the closing copy instead of handing it the arguments. True once it
    /// owns the mutex.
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
            // An abandoned mutex is ours now.
            IsFirst = true;
        }

        return IsFirst;
    }

    /// <summary>Not the first copy and not an update restart (PLAN.md Updates).</summary>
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
    /// <c>SSH_INSTANCE_NAME</c> (tests), else per exe file: builds in different folders get their own windows, and the
    /// same exe hands over.
    /// </summary>
    public static string DefaultName() =>
        Environment.GetEnvironmentVariable(NameVariable) is { Length: > 0 } name
            ? name.Trim()
            : ThisExe;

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

    /// <summary>Test seam counting the listener's loops.</summary>
    internal int Iterations => Volatile.Read(ref _iterations);

    /// <summary>
    /// Starts the listener. The callback runs on its thread; false means no window for the arguments. A copy not first
    /// waits for the holder to end, which is impossible for an elevated one.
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

    /// <summary>On the listener thread; true once it owns the mutex.</summary>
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
            // Test seam: a spinning listener loops thousands of times a second.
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

                // A stalled client must not block the only pipe instance: capped 5 s read.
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
                // Client gone, or another owner holds the pipe name: wait instead of spinning.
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

    /// <summary>False when no copy answers or it has no window. A busy one has them; wait at most ten seconds.</summary>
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

    /// <summary>Drops null elements from a broken or crafted sender, and a throw never ends the listener.</summary>
    private static bool Deliver(Func<string[], bool> onArguments, string[] args)
    {
        try
        {
            return onArguments(args.OfType<string>().ToArray());
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or InvalidOperationException or IOException or ObjectDisposedException or InvalidCastException)
        {
            // The handoff is dropped, and listening goes on.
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
                // Never owned: the listener failed.
            }
        }

        _mutex?.Dispose();
        _stop?.Dispose();
    }
}
