using System.Globalization;
using System.IO;
using System.Text;

namespace Ssh.App;

/// <summary>
/// One session's log file (PLAN.md 5): plain text, UTF-8 without a BOM, one
/// file per run in the configured folder. Writes are buffered; a failure to
/// write stops the log and is raised once as <see cref="Failed"/>.
/// </summary>
public sealed class SessionLog : IDisposable
{
    private const int BufferSize = 1 << 16;

    private readonly Lock _gate = new();
    private readonly LogText _filter;
    private readonly FileStream _stream;
    private readonly StreamWriter _writer;
    private readonly Timer _flush;
    private bool _stopped;
    private bool _failed;
    private bool _lineEnded = true;

    private SessionLog(string path, FileStream stream, LogText filter)
    {
        Path = path;
        _stream = stream;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), BufferSize);
        _filter = filter;
        _flush = new Timer(_ => FlushQuietly(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The whole path, for the status line's tooltip.</summary>
    public string Path { get; }

    /// <summary>Raised once when the file can no longer be written.</summary>
    public event Action<string>? Failed;

    /// <summary>Makes the folder, picks a free name and writes the header.</summary>
    public static SessionLog Start(string folder, string name, string header, bool timestamps)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        Directory.CreateDirectory(folder);
        DateTime now = DateTime.Now;
        string path = NextPath(folder, name, now);
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        var log = new SessionLog(path, stream, new LogText(() => DateTime.Now, timestamps));
        log._writer.Write(header + "\n");
        log._writer.Flush();
        return log;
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
                _lineEnded = filtered.EndsWith('\n');
                _flush.Change(1000, Timeout.Infinite);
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

    private void FlushQuietly()
    {
        lock (_gate)
        {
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
