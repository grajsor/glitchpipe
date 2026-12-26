using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace Ssh.App;

/// <summary>
/// One session's log file (PLAN.md 5): plain text, UTF-8 without a BOM, one
/// file per run in the configured folder. At <see cref="MaxBytes"/> it ends and
/// continues in a new file. The caller only filters the text and puts it in a
/// queue; the log's own thread writes the files, so no lock is held for a
/// folder that is slow or gone. The session's reader waits for such a folder in
/// <see cref="WaitForRoom"/>. A failure to write, or a folder that takes nothing
/// for 5 s, stops the log and is raised once as <see cref="Failed"/>.
/// </summary>
public sealed class SessionLog : IDisposable
{
    /// <summary>A log ends at this size and continues in a new file (PLAN.md 5).</summary>
    public const long MaxBytes = 100L * 1024 * 1024;

    /// <summary>With these bytes waiting for the folder the output waits too (PLAN.md 5).</summary>
    private const int MaxWaiting = 4 * 1024 * 1024;

    /// <summary>What a waiting text takes besides its bytes, about: the array's own and its place in the queue.</summary>
    private const int TextOverhead = 32;

    /// <summary>With this much waiting the file is written at once; less waits a second for more.</summary>
    private const int BufferSize = 1 << 16;

    /// <summary>How long the end of the app waits for the last text, of all logs together (PLAN.md 5).</summary>
    private static readonly TimeSpan EndWait = TimeSpan.FromSeconds(2);

    private static readonly Lock s_endsGate = new();

    /// <summary>Done when every log that was stopped has written its last text.</summary>
    private static Task s_ends = Task.CompletedTask;

    /// <summary>When the app's end began to wait for <see cref="s_ends"/>; 0 before.</summary>
    private static long s_waitBegan;

    /// <summary>Guards what follows it up to <see cref="_stoppedAt"/>; never held while a file is touched.</summary>
    private readonly object _gate = new();
    private Queue<byte[]> _waiting = new();
    private bool _stopped;
    private DateTime _stoppedAt;

    /// <summary>What is not yet written, each text with its <see cref="TextOverhead"/>.</summary>
    private int _size;
    private readonly TaskCompletionSource _ended = new();
    private readonly LogText _filter;
    private readonly string _folder;
    private readonly string _name;
    private readonly string _header;
    private readonly long _maxBytes;

    // The log's own thread alone uses these once it runs.
    private FileStream _file;
    private long _bytes;
    private bool _lineEnded = true;

    private SessionLog(string folder, string name, string header, bool timestamps, long maxBytes)
    {
        _folder = folder;
        _name = Sanitize(name);
        _header = header;
        _maxBytes = maxBytes;
        _filter = new LogText(() => DateTime.Now, timestamps);
        _file = OpenNext();
        WriteLine(_file, header);
        _file.Flush();
    }

    /// <summary>The whole path of the file being written, for the status line's tooltip.</summary>
    public string Path { get; private set; } = string.Empty;

    /// <summary>Raised once, with the status line's words, when the log stops by itself; on any thread.</summary>
    public event Action<string>? Failed;

    /// <summary>Makes the folder, picks a free name and writes the header.</summary>
    public static SessionLog Start(string folder, string name, string header, bool timestamps, long maxBytes = MaxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        Directory.CreateDirectory(folder);
        var log = new SessionLog(folder, name, header, timestamps, maxBytes);
        new Thread(log.WriteFiles) { IsBackground = true, Name = "session log" }.Start();
        return log;
    }

    /// <summary>
    /// Filters one chunk of the remote's output and leaves it to the log's
    /// thread; never waits for the folder. One call at a time.
    /// </summary>
    public void Write(string text)
    {
        string filtered = _filter.Write(text);
        if (filtered.Length == 0)
        {
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(filtered);
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _waiting.Enqueue(bytes);
            int size = Interlocked.Add(ref _size, bytes.Length + TextOverhead);
            if (_waiting.Count == 1 || size >= BufferSize)
            {
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// The session's reader asks this before each piece of output, with no lock
    /// held; never the window's thread. While the folder is behind it waits
    /// here, and with it the server. A log that was stopped lets it go at once,
    /// and a folder that takes nothing for 5 s ends the log.
    /// </summary>
    public void WaitForRoom()
    {
        if (Volatile.Read(ref _size) < MaxWaiting)
        {
            return;
        }

        lock (_gate)
        {
            // In looks, not by the clock, which runs on while the PC sleeps.
            int before = 0;
            int looks = 0;
            while (!_stopped && Volatile.Read(ref _size) is int size && size >= MaxWaiting)
            {
                if (size != before)
                {
                    before = size;
                    looks = 0;
                }
                else if (++looks == 10)
                {
                    break;
                }

                _ = Monitor.Wait(_gate, 500);
            }

            if (looks < 10)
            {
                return;
            }
        }

        GiveUp();
    }

    /// <summary>The folder does not keep up: the log ends with the text it has, and the tab hears why.</summary>
    public void GiveUp()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            End();
        }

        Failed?.Invoke("log stopped · the folder does not keep up");
    }

    /// <summary>Takes no more text. The log's thread writes what waits and the last line, and closes the file.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (!_stopped)
            {
                End();
            }
        }
    }

    /// <summary><see cref="Close"/>, and waits for the file.</summary>
    public void Stop()
    {
        Close();
        _ = _ended.Task.Wait(EndWait);
    }

    public void Dispose() => Stop();

    /// <summary>
    /// The app ends, and the logs' threads with it: waits until every log that
    /// was stopped has written its last text, 2 s at most for all of them,
    /// counted from the first call (a sign-out calls twice).
    /// </summary>
    public static void WaitForEnds()
    {
        Task ends;
        TimeSpan left;
        lock (s_endsGate)
        {
            if (s_waitBegan == 0)
            {
                s_waitBegan = Stopwatch.GetTimestamp();
            }

            ends = s_ends;
            left = EndWait - Stopwatch.GetElapsedTime(s_waitBegan);
        }

        if (left > TimeSpan.Zero)
        {
            _ = ends.Wait(left);
        }
    }

    /// <summary>The caller holds the gate.</summary>
    private void End()
    {
        _stopped = true;
        _stoppedAt = DateTime.Now;
        Monitor.PulseAll(_gate);
        lock (s_endsGate)
        {
            s_ends = s_ends.IsCompleted ? _ended.Task : Task.WhenAll(s_ends, _ended.Task);
        }
    }

    /// <summary>
    /// The log's own thread. Compiled in full before it begins: .NET otherwise
    /// does that in the middle of a flood, and 60 to 80 ms of text pile up meanwhile.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void WriteFiles()
    {
        var texts = new Queue<byte[]>();
        try
        {
            bool last;
            do
            {
                lock (_gate)
                {
                    while (_waiting.Count == 0 && !_stopped)
                    {
                        _ = Monitor.Wait(_gate);
                    }

                    // One wait, not one after each text: output that keeps
                    // coming reaches the file every second too (I-2).
                    if (!_stopped && Volatile.Read(ref _size) < BufferSize)
                    {
                        _ = Monitor.Wait(_gate, 1000);
                    }

                    (texts, _waiting) = (_waiting, texts);
                    last = _stopped;
                }

                while (texts.TryDequeue(out byte[]? text))
                {
                    WriteText(text);
                }

                _file.Flush();
            }
            while (!last);

            EndLine();
            WriteLine(_file, $"== stopped {_stoppedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} ==");
            _file.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool stopped;
            lock (_gate)
            {
                stopped = _stopped;
                _stopped = true;
                _waiting.Clear();
                Monitor.PulseAll(_gate);
            }

            if (!stopped)
            {
                Failed?.Invoke($"log not written: {ex.Message}");
            }
        }
        finally
        {
            DisposeFile();
            _ended.SetResult();
        }
    }

    private static void WriteLine(FileStream file, string line) => file.Write(Encoding.UTF8.GetBytes(line + "\n"));

    private void WriteText(byte[] text)
    {
        // In pieces: what was held for a log that opened late is one text of
        // up to 6 MiB, and WaitForRoom must see that the folder takes it.
        for (int at = 0; at < text.Length; at += BufferSize)
        {
            int length = Math.Min(BufferSize, text.Length - at);
            _file.Write(text, at, length);
            Written(length);
        }

        Written(TextOverhead);
        _bytes += text.Length;
        _lineEnded = text[^1] == '\n';
        if (_bytes >= _maxBytes)
        {
            Rotate();
        }
    }

    /// <summary>The folder took this much; the reader goes on when there is room again.</summary>
    private void Written(int size)
    {
        int left = Interlocked.Add(ref _size, -size);
        if (left < MaxWaiting && left + size >= MaxWaiting)
        {
            lock (_gate)
            {
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void EndLine()
    {
        if (!_lineEnded)
        {
            WriteLine(_file, string.Empty);
            _lineEnded = true;
        }
    }

    private void Rotate()
    {
        EndLine();
        string previous = System.IO.Path.GetFileName(Path);

        // The next file first: the line that names it is written once it is there.
        using FileStream full = _file;
        _file = OpenNext();
        WriteLine(full, $"== continued in {System.IO.Path.GetFileName(Path)} ==");
        WriteLine(_file, _header);
        WriteLine(_file, $"== continued from {previous} ==");
        _bytes = 0;
    }

    /// <summary>
    /// Makes the next file and sets <see cref="Path"/>. Making it is what takes
    /// the name: another tab's log may start in the same moment.
    /// </summary>
    private FileStream OpenNext()
    {
        string name = $"{_name}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        for (int copy = 1; ; copy++)
        {
            string path = System.IO.Path.Combine(_folder, copy == 1 ? $"{name}.log" : $"{name}-{copy}.log");
            try
            {
                var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.SequentialScan);
                Path = path;
                return file;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Taken: the next name.
            }
        }
    }

    private void DisposeFile()
    {
        try
        {
            _file.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Sanitize(string name)
    {
        char[] invalid = System.IO.Path.GetInvalidFileNameChars();
        string safe = string.Concat(name.Select(character => invalid.Contains(character) ? '_' : character));
        return safe.Length == 0 ? "log" : safe;
    }
}
