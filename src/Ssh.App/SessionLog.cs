using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace Ssh.App;

/// <summary>
/// One session's log file (PLAN.md 5): plain text, UTF-8 without BOM, one file per run, continued in a new file at
/// <see cref="MaxBytes"/>. Callers only queue text and the log's own thread writes it, so no lock is held for a slow or
/// missing folder; the session's reader waits for it in <see cref="WaitForRoom"/>. A failed write, or a folder that
/// takes nothing for 5 s, stops the log and raises <see cref="Failed"/> once.
/// </summary>
public sealed class SessionLog : IDisposable
{
    public const long MaxBytes = 100L * 1024 * 1024;

    /// <summary>With this many bytes waiting, the output waits too (PLAN.md 5).</summary>
    private const int MaxWaiting = 4 * 1024 * 1024;

    /// <summary>About what a waiting text takes besides its bytes.</summary>
    private const int TextOverhead = 32;

    /// <summary>With this much waiting the file is written at once, otherwise after a second.</summary>
    private const int BufferSize = 1 << 16;

    /// <summary>How long the end of the app waits for the last text, of all logs together (PLAN.md 5).</summary>
    private static readonly TimeSpan EndWait = TimeSpan.FromSeconds(2);

    private static readonly Lock s_endsGate = new();

    /// <summary>Done when every log that was stopped has written its last text.</summary>
    private static Task s_ends = Task.CompletedTask;

    /// <summary>When the app's end began to wait for <see cref="s_ends"/>; 0 before.</summary>
    private static long s_waitBegan;

    /// <summary>Guards the fields down to <see cref="_stoppedAt"/>. It is never held while a file is touched.</summary>
    private readonly object _gate = new();
    private Queue<byte[]> _waiting = new();
    private bool _stopped;
    private DateTime _stoppedAt;

    /// <summary>The bytes not yet written, plus <see cref="TextOverhead"/> for each text.</summary>
    private int _size;
    private readonly TaskCompletionSource _ended = new();
    private readonly LogText _filter;
    private readonly string _folder;
    private readonly string _name;
    private readonly string _header;
    private readonly long _maxBytes;

    // Once it runs, only the log's own thread uses these.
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

    public static SessionLog Start(string folder, string name, string header, bool timestamps, long maxBytes = MaxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        Directory.CreateDirectory(folder);
        var log = new SessionLog(folder, name, header, timestamps, maxBytes);
        new Thread(log.WriteFiles) { IsBackground = true, Name = "session log" }.Start();
        return log;
    }

    /// <summary>Filters output and queues it, without waiting for the folder. Only one caller at a time.</summary>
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
    /// The session's reader calls this before each piece of output, with no lock held, never on the UI thread. It waits
    /// while the folder is behind, and so does the server. A stopped log returns at once, and a folder that takes
    /// nothing for 5 s ends the log.
    /// </summary>
    public void WaitForRoom()
    {
        if (Volatile.Read(ref _size) < MaxWaiting)
        {
            return;
        }

        lock (_gate)
        {
            // Counts looks, not time: the clock runs on while the PC sleeps.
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

    /// <summary>The folder cannot keep up, so the log ends with the text it has.</summary>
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

    /// <summary>Like <see cref="Close"/>, but waits for the file.</summary>
    public void Stop()
    {
        Close();
        _ = _ended.Task.Wait(EndWait);
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Called when the app ends: waits until all stopped logs are written, at most 2 s in all from the first call (a
    /// sign-out calls twice).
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
    /// The log's own thread. Compiled in full before it begins: otherwise .NET does that in the middle of a flood, and
    /// 60 to 80 ms of text pile up.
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

                    // One wait, not one after each text: output that keeps coming reaches the file every second too.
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
        // Write in pieces. A log that opened late may hold 6 MiB in one text, and WaitForRoom must see the folder take
        // it.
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

        // Open the next file first, so the line that names it is true.
        using FileStream full = _file;
        _file = OpenNext();
        WriteLine(full, $"== continued in {System.IO.Path.GetFileName(Path)} ==");
        WriteLine(_file, _header);
        WriteLine(_file, $"== continued from {previous} ==");
        _bytes = 0;
    }

    /// <summary>Creating the file is what takes the name, as another tab's log may start at the same moment.</summary>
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
