using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Ssh.App;

/// <summary>
/// Dropped virtual files (PLAN.md 7.1), as from Outlook or an Explorer zip folder: written to the app's own folder on
/// their own thread, then copied.
/// </summary>
/// <remarks>The other program may stall or end at any call. It gives the files only until the drop returns, so the drop
/// handler waits there for <see cref="Reading"/>.</remarks>
internal sealed class VirtualDrop
{
    private const string Descriptor = "FileGroupDescriptorW";

    /// <summary>A FILEDESCRIPTORW: its attributes are at 36, its changed time at 56, its size at 64 and its name at 72.</summary>
    private const int EntrySize = 592;
    private const int MaxName = 260;

    private const int HasAttributes = 0x4;
    private const int HasChanged = 0x20;
    private const int HasSize = 0x40;

    /// <summary>How much of the disk stays free, or half of what was free if that is less.</summary>
    private const long KeepsFree = 1L << 30;

    private static readonly TimeSpan WatchEvery = TimeSpan.FromMilliseconds(500);

    private readonly IDataObject _data;
    private readonly string _toFolder;
    private readonly string _folder = Path.GetFullPath(Path.Combine(FileView.ViewRoot, Guid.NewGuid().ToString("N")[..8]));
    private readonly string _files;
    private readonly TaskCompletionSource<bool> _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _buffer = new byte[256 * 1024];

    /// <summary>Names written below <see cref="_files"/>, and how many wanted each.</summary>
    private readonly Dictionary<string, int> _taken = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Top-level names: these are copied, with their content.</summary>
    private readonly HashSet<string> _tops = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CopyItem> _items = [];

    private volatile string _name = string.Empty;
    private volatile bool _full;
    private volatile bool _over;
    private long _bytes;
    private long _movedAt = Environment.TickCount64;
    private long _floor;
    private uint _thread;

    /// <summary>The program has ended: the files left are not asked for one by one.</summary>
    private bool _gone;

    public VirtualDrop(IDataObject data, string toFolder)
    {
        _data = data;
        _toFolder = toFolder;
        _files = Path.Combine(_folder, "files");
    }

    /// <summary>One at a time: each waits inside its drop, so the first would end only after the last. Window's thread only.</summary>
    public static bool IsBusy { get; set; }

    /// <summary>True when read, with <see cref="Items"/> or <see cref="Problem"/>. False when stopped, with nothing left.</summary>
    public Task<bool> Reading => _reading.Task;

    /// <summary>Why nothing of it is copied; null when it is.</summary>
    public string? Problem { get; private set; }

    /// <summary>Includes what could not be read, for the report.</summary>
    public IReadOnlyList<CopyItem> Items => _items;

    /// <summary>The row's words while it is read.</summary>
    public string Words
    {
        get
        {
            long silent = (Environment.TickCount64 - Interlocked.Read(ref _movedAt)) / 1000;
            long bytes = Interlocked.Read(ref _bytes);
            return (_name.Length == 0 ? "reading what was dropped" : $"reading {FileWords.Visible(_name)}") +
                (bytes > 0 ? $" · {FileText.Size(bytes)}" : string.Empty) +
                (silent >= 2 ? $" · nothing came for {silent} s" : string.Empty);
        }
    }

    public static bool IsOffered(DragEventArgs e) =>
        !IsBusy && (e.AllowedEffects & DragDropEffects.Copy) != 0 && e.Data is IDataObject && e.Data.GetDataPresent(Descriptor);

    public void Start()
    {
        // Not a pool thread: a program that never answers would keep it.
        var thread = new Thread(Run) { IsBackground = true, Name = "dropped files" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    /// <summary>Returns at once; the drop's thread deletes the files when its call ends.</summary>
    public void Stop()
    {
        if (_reading.TrySetResult(false))
        {
            CancelCall();
        }
    }

    /// <summary>When the copy has ended, however it did.</summary>
    public async Task DeleteAfterAsync(Task copy)
    {
        await Task.WhenAny(copy).ConfigureAwait(false);
        await Task.Run(Delete).ConfigureAwait(false);
    }

    private bool IsEnded => _full || _reading.Task.IsCompleted;

    private void Run()
    {
        _thread = GetCurrentThreadId();
        _ = CoEnableCallCancellation(IntPtr.Zero);
        using (new Timer(_ => Watch(), null, WatchEvery, WatchEvery))
        {
            try
            {
                Read();
            }
            catch (Exception ex)
            {
                // Their object can throw anything, which on this thread would end the app.
                Problem = $"what was dropped cannot be read: {OneLine((ex as SourceException)?.InnerException ?? ex)}";
            }
        }

        _over = true;
        if (_full)
        {
            Problem = $"not enough room on {Path.GetPathRoot(_folder)?.TrimEnd('\\')} for what was dropped";
        }

        if (!_reading.TrySetResult(true) || Problem is not null)
        {
            Delete();
        }
    }

    private void Read()
    {
        List<Given> given = List();
        if (given.Count == 0)
        {
            Problem = "there was no file in what was dropped";
            return;
        }

        if (given.Count > ServerDrag.MaxDragItems)
        {
            Problem = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"over {ServerDrag.MaxDragItems:N0} files · too many to drop");
            return;
        }

        long free = Free();
        Interlocked.Exchange(ref _floor, Math.Min(KeepsFree, free / 2));
        if (given.Sum(file => (double)Math.Max(0, file.Size)) > free - _floor)
        {
            _full = true;
            return;
        }

        Directory.CreateDirectory(_files);
        for (int i = 0; i < given.Count && !IsEnded; i++)
        {
            Take(i, given[i]);
        }

        if (IsEnded)
        {
            return;
        }

        _items.InsertRange(0, _tops.Select(name =>
        {
            FileEntry? entry = LocalFiles.Entry(Path.Combine(_files, name));
            return Item(entry ?? new FileEntry(name, FileKind.File, 0, DateTime.MinValue, false)) with { Gone = entry is null };
        }));
    }

    private CopyItem Item(FileEntry entry) => new(CopyDirection.ToServer, _files, entry, _toFolder, Ask: true) { Passing = true };

    /// <summary>The files as the program lists them. Nothing in the list is trusted yet.</summary>
    private List<Given> List()
    {
        STGMEDIUM medium = Get(Descriptor, -1, TYMED.TYMED_HGLOBAL);
        try
        {
            long size = (long)GlobalSize(medium.unionmember);
            IntPtr list = medium.tymed == TYMED.TYMED_HGLOBAL && size >= 4 ? GlobalLock(medium.unionmember) : IntPtr.Zero;
            if (list == IntPtr.Zero)
            {
                return [];
            }

            try
            {
                int count = Marshal.ReadInt32(list);
                if (count < 0 || count > (size - 4) / EntrySize)
                {
                    throw new InvalidDataException("its list of files is cut short");
                }

                // One more than are taken is enough to refuse them.
                var given = new List<Given>();
                for (int i = 0; i < Math.Min(count, ServerDrag.MaxDragItems + 1); i++)
                {
                    IntPtr entry = list + 4 + (EntrySize * i);
                    int flags = Marshal.ReadInt32(entry);
                    bool folder = (flags & HasAttributes) != 0 && (Marshal.ReadInt32(entry, 36) & (int)FileAttributes.Directory) != 0;
                    long length = ((long)Marshal.ReadInt32(entry, 64) << 32) | (uint)Marshal.ReadInt32(entry, 68);
                    string name = Marshal.PtrToStringUni(entry + 72, MaxName);
                    int end = name.IndexOf('\0', StringComparison.Ordinal);
                    given.Add(new Given(
                        end < 0 ? name : name[..end],
                        folder,
                        !folder && (flags & HasSize) != 0 && length >= 0 ? length : -1,
                        (flags & HasChanged) != 0 ? Marshal.ReadInt64(entry, 56) : 0));
                }

                return given;
            }
            finally
            {
                _ = GlobalUnlock(medium.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    private void Take(int index, Given file)
    {
        string[] parts = file.Name.Split('\\');
        if (parts.Select(FileNames.WindowsProblem).FirstOrDefault(problem => problem is not null) is { } bad)
        {
            Leave(file.Name, bad, skipped: true);
            return;
        }

        if (_gone)
        {
            Leave(file.Name, ProgramEnded, skipped: false);
            return;
        }

        _name = file.Name;
        string? made = null;
        try
        {
            if (file.IsFolder)
            {
                Directory.CreateDirectory(Place(file.Name));
                _taken.TryAdd(file.Name, 1);
                AddTop(file.Name);
                return;
            }

            // Two mails can have one subject.
            string name = file.Name;
            string stem = Path.Combine(Path.GetDirectoryName(name) ?? string.Empty, Path.GetFileNameWithoutExtension(name));
            while (!_taken.TryAdd(name, 1))
            {
                name = $"{stem} ({++_taken[file.Name]}){Path.GetExtension(name)}";
            }

            string place = Place(name);
            Directory.CreateDirectory(Path.GetDirectoryName(place)!);
            made = place;
            bool whole = Write(index, file, place);
            if (IsEnded)
            {
                return;
            }

            if (!whole)
            {
                Leave(file.Name, "it came with another size than its program said", skipped: false);
                TryDelete(place);
                return;
            }

            if (file.Changed > 0 && file.Changed <= DateTime.MaxValue.ToFileTimeUtc())
            {
                File.SetLastWriteTimeUtc(place, DateTime.FromFileTimeUtc(file.Changed));
            }

            AddTop(name);
        }
        catch (SourceException ex)
        {
            int code = ex.InnerException!.HResult;
            _gone = IsProgramGone(code);
            Leave(file.Name, _gone ? ProgramEnded : $"its program could not give it (0x{code:X8})", skipped: false);
            TryDelete(made);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
        {
            if (ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80030070))
            {
                _full = true; // the disk is, and every file after it would fail too
                return;
            }

            Leave(file.Name, OneLine(ex).Replace(_files + "\\", string.Empty, StringComparison.OrdinalIgnoreCase), skipped: false);
            TryDelete(made);
        }
    }

    private void AddTop(string name) => _tops.Add(name.Split('\\')[0]);

    private void Leave(string name, string reason, bool skipped) =>
        _items.Add(Item(new FileEntry(name, FileKind.File, 0, DateTime.MinValue, false)) with { NotRead = (reason, skipped) });

    /// <summary>The path as Windows reads it must be exactly this place.</summary>
    private string Place(string name)
    {
        string place = Path.Combine(_files, name);
        return string.Equals(Path.GetFullPath(place), place, StringComparison.Ordinal) && place.StartsWith(_files + "\\", StringComparison.Ordinal)
            ? place
            : throw new IOException("the name leads somewhere else");
    }

    /// <summary>False when more or less came than the program said.</summary>
    private bool Write(int index, Given file, string place)
    {
        STGMEDIUM medium = Get("FileContents", index, TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTORAGE);
        try
        {
            switch (medium.unionmember == IntPtr.Zero ? TYMED.TYMED_NULL : medium.tymed)
            {
                case TYMED.TYMED_ISTREAM:
                    return WriteStream(medium.unionmember, file.Size, place);
                case TYMED.TYMED_HGLOBAL:
                    return WriteMemory(medium.unionmember, file.Size, place);
                case TYMED.TYMED_ISTORAGE:
                    WriteStorage(medium.unionmember, place);
                    return true;
                default:
                    throw new IOException("its program gave no file");
            }
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    private bool WriteStream(IntPtr unknown, long stated, string place)
    {
        var stream = (IStream)Marshal.GetObjectForIUnknown(unknown);
        IntPtr count = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            long own = 0;
            try
            {
                stream.Stat(out STATSTG stat, 1); // without its name
                own = stat.cbSize;
                stream.Seek(0, 0, IntPtr.Zero);
            }
            catch (Exception)
            {
                // Not every stream can do these two; a dead program shows on read.
            }

            long came = 0;
            using var target = new FileStream(place, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
            while (!IsEnded)
            {
                Marshal.WriteInt32(count, 0);
                Ask(() => stream.Read(_buffer, _buffer.Length, count));
                int got = Marshal.ReadInt32(count);
                if (got <= 0)
                {
                    break;
                }

                came += got;
                if (got > _buffer.Length || (stated > 0 && came > Math.Max(stated, own)))
                {
                    return false;
                }

                target.Write(_buffer, 0, got);
                Moved(got);
            }

            return stated <= 0 || came == stated || came == own;
        }
        finally
        {
            Marshal.FreeHGlobal(count);
            _ = Marshal.ReleaseComObject(stream);
        }
    }

    private bool WriteMemory(IntPtr handle, long stated, string place)
    {
        // The block can be longer than what is in it: Windows rounds it up.
        long size = (long)GlobalSize(handle);
        if (stated > size)
        {
            return false;
        }

        IntPtr memory = size == 0 ? IntPtr.Zero : GlobalLock(handle);
        try
        {
            using var target = new FileStream(place, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
            long left = memory == IntPtr.Zero ? 0 : stated >= 0 ? stated : size;
            for (long at = 0; left > 0 && !IsEnded;)
            {
                int part = (int)Math.Min(left, _buffer.Length);
                Marshal.Copy(new IntPtr(memory.ToInt64() + at), _buffer, 0, part);
                target.Write(_buffer, 0, part);
                Moved(part);
                at += part;
                left -= part;
            }
        }
        finally
        {
            if (memory != IntPtr.Zero)
            {
                _ = GlobalUnlock(handle);
            }
        }

        return true;
    }

    /// <summary>A whole mail comes as a storage (a <c>.msg</c> file), which its program writes into ours.</summary>
    private void WriteStorage(IntPtr unknown, string place)
    {
        var source = (IStorage)Marshal.GetObjectForIUnknown(unknown);
        try
        {
            // Not Windows' storage file: it would stay open and growing while the program holds it, even after a stop.
            using var bytes = new StorageBytes(place, Moved);
            Marshal.ThrowExceptionForHR(StgCreateDocfileOnILockBytes(bytes, 0x1012, 0, out IStorage target)); // a new one, for us alone
            try
            {
                Ask(() => source.CopyTo(0, IntPtr.Zero, IntPtr.Zero, target));
                target.Commit(0);
            }
            finally
            {
                _ = Marshal.FinalReleaseComObject(target);
            }
        }
        finally
        {
            _ = Marshal.ReleaseComObject(source);
        }
    }

    private STGMEDIUM Get(string format, int index, TYMED kinds)
    {
        var wanted = new FORMATETC
        {
            cfFormat = (short)DataFormats.GetDataFormat(format).Id,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = index,
            tymed = kinds,
        };
        STGMEDIUM medium = default;
        Ask(() => _data.GetData(ref wanted, out medium));
        Moved(0);
        return medium;
    }

    /// <summary>Marks a failure as the program's, not this disk's.</summary>
    private static void Ask(Action call)
    {
        try
        {
            call();
        }
        catch (Exception ex)
        {
            throw new SourceException(ex);
        }
    }

    private void Moved(int bytes)
    {
        Interlocked.Add(ref _bytes, bytes);
        Interlocked.Exchange(ref _movedAt, Environment.TickCount64);
    }

    /// <summary>On a timer, as the reading thread may be stuck in a call: watches disk space and pushes a stop through.</summary>
    private void Watch()
    {
        if (_over)
        {
            return;
        }

        if (Interlocked.Read(ref _floor) is > 0 and long floor && Free() < floor)
        {
            _full = true;
        }

        if (IsEnded)
        {
            CancelCall();
        }
    }

    private void CancelCall()
    {
        if (_thread != 0 && !_over)
        {
            _ = CoCancelCall(_thread, 0);
        }
    }

    private long Free()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(_folder)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return long.MaxValue; // a share: it says itself when it is full
        }
    }

    private void Delete()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It was never made, or is in use: the start's clean-up takes it.
        }
    }

    private static void TryDelete(string? path)
    {
        try
        {
            if (path is not null)
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It goes with its folder.
        }
    }

    private const string ProgramEnded = "the program it was in has ended";

    /// <summary>RPC codes for a program that is gone.</summary>
    private static bool IsProgramGone(int code) =>
        unchecked((uint)code) is 0x800706BA or 0x800706BE or 0x80010007 or 0x80010012 or 0x80010108;

    private static string OneLine(Exception ex) => ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();

    /// <param name="Size">In bytes; -1 when the program did not say.</param>
    /// <param name="Changed">As a FILETIME; 0 when the program did not say.</param>
    private sealed record Given(string Name, bool IsFolder, long Size, long Changed);

    private sealed class SourceException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>OLE's structured storage, as far as it is used here.</summary>
    [ComImport]
    [Guid("0000000B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IStorage
    {
        void CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, int mode, int reserved1, int reserved2, out IStream stream);

        void OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved1, int mode, int reserved2, out IStream stream);

        void CreateStorage([MarshalAs(UnmanagedType.LPWStr)] string name, int mode, int reserved1, int reserved2, out IStorage storage);

        void OpenStorage([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr priority, int mode, IntPtr exclude, int reserved, out IStorage storage);

        void CopyTo(int excluded, IntPtr excludedIds, IntPtr excludedNames, IStorage target);

        void MoveElementTo([MarshalAs(UnmanagedType.LPWStr)] string name, IStorage target, [MarshalAs(UnmanagedType.LPWStr)] string newName, int flags);

        void Commit(int flags);
    }

    [ComImport]
    [Guid("0000000A-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ILockBytes
    {
        void ReadAt(long at, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] buffer, int count, IntPtr read);

        void WriteAt(long at, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] buffer, int count, IntPtr written);

        void Flush();

        void SetSize(long size);

        void LockRegion(long at, long count, int kind);

        void UnlockRegion(long at, long count, int kind);

        void Stat(out STATSTG stat, int flag);
    }

    /// <summary>The file a mail's storage is kept in. Once closed, further writes fail.</summary>
    /// <param name="grew">Told by how many bytes the file has grown.</param>
    [ComVisible(true)]
    private sealed class StorageBytes(string path, Action<int> grew) : ILockBytes, IDisposable
    {
        private readonly FileStream _file = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1);

        /// <summary>The program's calls come on any thread, also while this is closed.</summary>
        private readonly object _gate = new();
        private long _length;

        public void ReadAt(long at, byte[] buffer, int count, IntPtr read)
        {
            int got;
            lock (_gate)
            {
                _file.Position = at;
                got = _file.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
            }

            if (read != IntPtr.Zero)
            {
                Marshal.WriteInt32(read, got);
            }
        }

        public void WriteAt(long at, byte[] buffer, int count, IntPtr written)
        {
            lock (_gate)
            {
                _file.Position = at;
                _file.Write(buffer, 0, count);
                Note(at + count);
            }

            if (written != IntPtr.Zero)
            {
                Marshal.WriteInt32(written, count);
            }
        }

        public void Flush()
        {
        }

        public void SetSize(long size)
        {
            lock (_gate)
            {
                _file.SetLength(size);
                Note(size);
            }
        }

        public void LockRegion(long at, long count, int kind) => throw new NotSupportedException();

        public void UnlockRegion(long at, long count, int kind) => throw new NotSupportedException();

        public void Stat(out STATSTG stat, int flag)
        {
            lock (_gate)
            {
                stat = new STATSTG { type = 3, cbSize = _file.Length };
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _file.Dispose();
            }
        }

        private void Note(long end)
        {
            if (end > _length)
            {
                grew((int)Math.Min(end - _length, int.MaxValue));
                _length = end;
            }
        }
    }

    [DllImport("ole32.dll")]
    private static extern int StgCreateDocfileOnILockBytes(ILockBytes bytes, int mode, int reserved, out IStorage storage);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("ole32.dll")]
    private static extern int CoEnableCallCancellation(IntPtr reserved);

    [DllImport("ole32.dll")]
    private static extern int CoCancelCall(uint thread, uint timeout);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern int GlobalUnlock(IntPtr memory);
}
