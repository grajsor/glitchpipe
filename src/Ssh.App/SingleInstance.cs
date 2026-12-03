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

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private CancellationTokenSource? _stop;
    private Thread? _listener;

    public SingleInstance(string? name = null)
    {
        string instance = string.IsNullOrWhiteSpace(name) ? DefaultName() : name.Trim();
        _pipeName = "shh-" + instance;
        _mutex = new Mutex(initiallyOwned: true, @"Local\shh-" + instance, out bool created);
        IsFirst = created;
    }

    /// <summary>True for the copy that owns the mutex; a second copy must hand over and exit.</summary>
    public bool IsFirst { get; }

    public static string DefaultName() =>
        Environment.GetEnvironmentVariable(NameVariable) is { Length: > 0 } name ? name.Trim() : "main";

    /// <summary>Starts the pipe listener on a background thread; the callback runs there.</summary>
    public void Listen(Action<string[]> onArguments)
    {
        ArgumentNullException.ThrowIfNull(onArguments);
        if (!IsFirst)
        {
            return;
        }

        _stop = new CancellationTokenSource();
        _listener = new Thread(() =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    server.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
                    using var reader = new StreamReader(server);
                    if (reader.ReadLine() is { } line &&
                        JsonSerializer.Deserialize<string[]>(line) is { } args)
                    {
                        onArguments(args);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    // The client went away; the next start connects again.
                }
                catch (JsonException)
                {
                    // A malformed handoff is ignored; the window is still brought forward.
                }
            }
        })
        {
            IsBackground = true,
            Name = "shh single instance",
        };
        _listener.Start();
    }

    /// <summary>Sends this start's arguments to the running copy; false when none answers.</summary>
    public static bool TrySend(IReadOnlyList<string> args, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            using var client = new NamedPipeClientStream(".", "shh-" + DefaultName(), PipeDirection.Out);
            client.Connect((int)timeout.TotalMilliseconds);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(JsonSerializer.Serialize(args));
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stop?.Cancel();
        _listener?.Join(TimeSpan.FromSeconds(1));
        if (IsFirst)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // The mutex was never owned (a listener failure); nothing to release.
            }
        }

        _mutex.Dispose();
        _stop?.Dispose();
    }
}
