using System.Globalization;
using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>
/// One session's log file (PLAN.md 5): plain text, UTF-8 without a BOM, one
/// file per run in the configured folder. At <see cref="MaxBytes"/> it ends and
/// continues in a new file. Writes are buffered; a failure to write stops the
/// log and is raised once as <see cref="Failed"/>.
/// </summary>
public sealed class SessionLog : IDisposable
{
    /// <summary>A log ends at this size and continues in a new file (PLAN.md 5).</summary>
    public const long MaxBytes = 100L * 1024 * 1024;

    private const int BufferSize = 1 << 16;

    private readonly Lock _gate = new();
    private readonly LogText _filter;
    private readonly string _folder;
    private readonly string _name;
    private readonly string _header;
    private readonly long _maxBytes;
    private readonly Timer _flush;
    private FileStream _stream;
    private StreamWriter _writer;
    private long _bytes;
    private bool _stopped;
    private bool _failed;
    private bool _lineEnded = true;
    private bool _flushArmed;

    private SessionLog(string folder, string name, string header, bool timestamps, long maxBytes)
    {
        _folder = folder;
        _name = name;
        _header = header;
        _maxBytes = maxBytes;
        _filter = new LogText(() => DateTime.Now, timestamps);
        Path = NextPath(folder, name, DateTime.Now);
        _stream = Open(Path);
        _writer = new StreamWriter(_stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), BufferSize);
        _writer.Write(header + "\n");
        _bytes = 0;
        _lineEnded = true;
        _writer.Flush();
        _flush = new Timer(_ => FlushQuietly(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The whole path of the file being written, for the status line's tooltip.</summary>
    public string Path { get; private set; }

    /// <summary>Raised once when the file can no longer be written.</summary>
    public event Action<string>? Failed;

    /// <summary>Makes the folder, picks a free name and writes the header.</summary>
    public static SessionLog Start(string folder, string name, string header, bool timestamps, long maxBytes = MaxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        Directory.CreateDirectory(folder);
        return new SessionLog(folder, name, header, timestamps, maxBytes);
    }

    /// <summary>Filters and buffers one chunk of the remote's output.</summary>
    public void Write(string text)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            string filtered = _filter.Write(text);
            if (filtered.Length == 0)
            {
                return;
            }

            try
            {
                _writer.Write(filtered);
                _bytes += Encoding.UTF8.GetByteCount(filtered);
                _lineEnded = filtered.EndsWith('\n');
                if (_bytes >= _maxBytes)
                {
                    Rotate();
                }
                else
                {
                    ArmFlush();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(ex.Message);
            }
        }
    }

    /// <summary>Writes the last line, flushes and closes.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _flush.Dispose();
            try
            {
                if (!_lineEnded)
                {
                    _writer.Write('\n');
                }

                _writer.Write($"== stopped {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} ==\n");
                _writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file is gone; closing below is all that is left.
            }
            finally
            {
                DisposeFile();
            }
        }
    }

    private void Rotate()
    {
        try
        {
            if (!_lineEnded)
            {
                _writer.Write('\n');
                _bytes++;
                _lineEnded = true;
            }

            string previous = System.IO.Path.GetFileName(Path);
            string next = NextPath(_folder, _name, DateTime.Now);
            string continuedIn = $"== continued in {System.IO.Path.GetFileName(next)} ==";
            _writer.Write(continuedIn + "\n");
            _writer.Flush();
            DisposeFile();
            Path = next;
            _stream = Open(Path);
            _writer = new StreamWriter(_stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), BufferSize);
            string continuedFrom = $"== continued from {previous} ==";
            _writer.Write(_header + "\n");
            _writer.Write(continuedFrom + "\n");
            _writer.Flush();
            _bytes = 0;
            _lineEnded = true;
            ArmFlush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(ex.Message);
        }
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.SequentialScan);

    /// <summary>
    /// Arms the 1 s flush unless it is already armed: output that keeps coming
    /// must not push the deadline back, or the file never sees it (I-2).
    /// </summary>
    private void ArmFlush()
    {
        if (_flushArmed)
        {
            return;
        }

        _flushArmed = true;
        _flush.Change(1000, Timeout.Infinite);
    }

    private void FlushQuietly()
    {
        lock (_gate)
        {
            _flushArmed = false;
            if (_stopped)
            {
                return;
            }

            try
            {
                _writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(ex.Message);
            }
        }
    }

    private void Fail(string reason)
    {
        if (_failed)
        {
            return;
        }

        _failed = true;
        _stopped = true;
        _flush.Dispose();
        DisposeFile();
        Failed?.Invoke(reason);
    }

    private void DisposeFile()
    {
        try
        {
            _writer.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            _stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => Stop();

    private static string NextPath(string folder, string name, DateTime now)
    {
        string safe = Sanitize(name);
        string stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string path = System.IO.Path.Combine(folder, $"{safe}-{stamp}.log");
        for (int copy = 2; File.Exists(path); copy++)
        {
            path = System.IO.Path.Combine(folder, $"{safe}-{stamp}-{copy}.log");
        }

        return path;
    }

    private static string Sanitize(string name)
    {
        char[] invalid = System.IO.Path.GetInvalidFileNameChars();
        string safe = string.Concat(name.Select(character => invalid.Contains(character) ? '_' : character));
        return safe.Length == 0 ? "log" : safe;
    }
}
