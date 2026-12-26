using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

#pragma warning disable CA2201 // COM interop must return the documented HRESULTs.

namespace Ssh.App;

/// <summary>
/// The dragged server files, as Windows' virtual files (PLAN.md 7.1). The data
/// object and its streams live on a thread-pool thread: Explorer reads them
/// there, never on the window's thread. Created and marshalled by the pane.
/// </summary>
[ComVisible(true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The drag owns the token until EndOnce; Explorer holds the object, not the caller.")]
public sealed class ServerDrag : StandardOleMarshalObject, IDataObject, IDataObjectAsyncCapability
{
    /// <summary>The descriptor's entry is 592 bytes: the probe's measured offsets.</summary>
    private const int EntrySize = 592;

    /// <summary>After this many entries the walk stops and the drop copies nothing (vetting G-9).</summary>
    public const int MaxDragItems = 100_000;

    private static readonly short DescriptorFormat = (short)RegisterClipboardFormat("FileGroupDescriptorW");
    private static readonly short ContentsFormat = (short)RegisterClipboardFormat("FileContents");

    private readonly RemoteFiles _files;
    private readonly string _folder;
    private readonly IReadOnlyList<FileEntry> _entries;
    private readonly object _gate = new();
    private readonly object _buildGate = new();
    private readonly object _paceGate = new();
    private readonly object _channelGate = new();
    private readonly List<CopyProblem> _skipped = [];
    private List<DragItem>? _expanded;
    private SftpClient? _channel;
    private CancellationTokenSource? _paceStop;
    private CopyPace _pace = new();
    private volatile bool _dropped;
    private volatile bool _reading;
    private volatile bool _stopped;
    private volatile bool _capped;
    private volatile string? _cappedName;
    private int _ended;
    private int _asyncMode = 1;

    public ServerDrag(RemoteFiles files, string folder, IReadOnlyList<FileEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(entries);
        _files = files;
        _folder = folder;
        _entries = entries;
    }

    /// <summary>Set when the button is let go over a target.</summary>
    public bool Dropped
    {
        get => _dropped;
        set => _dropped = value;
    }

    /// <summary>Between <c>StartOperation</c> and <c>EndOperation</c>.</summary>
    public bool IsReading => _reading;

    /// <summary>True once the drag has ended (Explorer is done, or the tab stopped it).</summary>
    internal bool HasEnded => Volatile.Read(ref _ended) != 0;

    /// <summary>What the list could not take, known after it was made.</summary>
    public IReadOnlyList<CopyProblem> Skipped
    {
        get
        {
            lock (_gate)
            {
                return [.. _skipped];
            }
        }
    }

    /// <summary>
    /// The dragged name whose walk passed <see cref="MaxDragItems"/>, so the drop
    /// copied nothing; null otherwise (vetting G-9, R45-8).
    /// </summary>
    public string? CappedName => _cappedName;

    /// <summary>Once, on any thread, when Explorer is done (or the drag is stopped).</summary>
    public event Action? Ended;

    /// <summary>
    /// The server folder the walk is listing now, or null when it is done (also
    /// when it failed); raised on the walking thread, at most five times a
    /// second, the first folder always (PLAN.md 7.1).
    /// </summary>
    public event Action<string?>? Listing;

    private long _lastListing;

    private void RaiseListing(string folder)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastListing);
        if (last != 0 && now - last < 200)
        {
            return;
        }

        Interlocked.Exchange(ref _lastListing, now);
        Listing?.Invoke(folder);
    }

    /// <summary>DoDragDrop has returned: ends the drag unless Explorer is reading.</summary>
    public void Returned()
    {
        if (!_reading)
        {
            EndOnce();
        }
    }

    /// <summary>Every later call fails; the drag ends.</summary>
    public void Stop()
    {
        _stopped = true;
        EndOnce();
    }

    /// <summary>One read-ahead limit for all of the drag's streams.</summary>
    internal int PaceLimit => _pace.Limit;

    /// <summary>
    /// The file's stream and its size now: a file that changed after the walk
    /// is read whole, as it is (vetting R45-7 put back the stat G-8 had dropped).
    /// </summary>
    internal (SftpFileStream Stream, long Size) OpenStream(string path)
    {
        SftpClient channel = Channel();
        SftpFileAttributes attributes = channel.GetAttributes(path);
        return (channel.Open(path, FileMode.Open, FileAccess.Read), (long)attributes.Size);
    }

    internal void StartPace()
    {
        lock (_paceGate)
        {
            if (_paceStop is not null || HasEnded)
            {
                // Ended while the file was opened: nobody would stop it any more.
                return;
            }

            _paceStop = new CancellationTokenSource();
            _pace.Start(_files.PingAsync, _paceStop.Token);
        }
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        if (format.cfFormat == DescriptorFormat)
        {
            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = Descriptor(Items());
            return;
        }

        if (format.cfFormat == ContentsFormat && format.lindex >= 0)
        {
            List<DragItem> items = Items();
            if (format.lindex >= items.Count || items[format.lindex].Folder)
            {
                throw new COMException("", unchecked((int)0x80040064));
            }

            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject(
                new FileContents(this, items[format.lindex]), typeof(IStream));
            return;
        }

        throw new COMException("", unchecked((int)0x80040064));
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException("", unchecked((int)0x80040064));

    public int QueryGetData(ref FORMATETC format) =>
        format.cfFormat == DescriptorFormat || format.cfFormat == ContentsFormat ? 0 : unchecked((int)0x80040064);

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        return 0x40130; // DATA_S_SAMEFORMATETC
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) =>
        throw new COMException("", unchecked((int)0x80004001));

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        var formats = new[]
        {
            new FORMATETC { cfFormat = DescriptorFormat, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL },
            new FORMATETC { cfFormat = ContentsFormat, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_ISTREAM },
        };
        _ = SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out IEnumFORMATETC enumerator);
        return enumerator;
    }

    public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection) =>
        throw new COMException("", unchecked((int)0x80040003));

    public void DUnadvise(int connection)
    {
    }

    public int EnumDAdvise(out IEnumSTATDATA enumAdvise)
    {
        enumAdvise = null!;
        return unchecked((int)0x80040003);
    }

    void IDataObjectAsyncCapability.SetAsyncMode(int on) => _asyncMode = on;

    void IDataObjectAsyncCapability.GetAsyncMode(out int on) => on = _asyncMode;

    void IDataObjectAsyncCapability.StartOperation(IntPtr border) => _reading = true;

    void IDataObjectAsyncCapability.InOperation(out int on) => on = _reading ? 1 : 0;

    void IDataObjectAsyncCapability.EndOperation(int hr, IntPtr border, uint effects)
    {
        _reading = false;
        EndOnce();
    }

    private SftpClient Channel()
    {
        lock (_channelGate)
        {
            if (HasEnded)
            {
                throw new COMException("", unchecked((int)0x80030005));
            }

            return _channel ??= _files.OpenCopyChannel();
        }
    }

    private void EndOnce()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? stop;
        lock (_paceGate)
        {
            stop = _paceStop;
            _paceStop = null;
        }

        stop?.Cancel();
        stop?.Dispose();
        _ = Task.Run(() =>
        {
            SftpClient? channel;
            lock (_channelGate)
            {
                channel = _channel;
                _channel = null;
            }

            try
            {
                channel?.Dispose();
            }
            catch (Exception ex) when (ex is SshException or SshConnectionException or ObjectDisposedException or IOException)
            {
                // A dead channel is already gone.
            }
        });

        Ended?.Invoke();
    }

    private List<DragItem> Items()
    {
        if (!_dropped)
        {
            return Dragged();
        }

        lock (_gate)
        {
            if (_expanded is not null)
            {
                return _expanded;
            }
        }

        // The list is made once; the gate is not held while it is made, so the
        // skips it adds can take it.
        lock (_buildGate)
        {
            lock (_gate)
            {
                if (_expanded is not null)
                {
                    return _expanded;
                }
            }

            List<DragItem> built = BuildExpanded();
            lock (_gate)
            {
                _expanded = built;
                return built;
            }
        }
    }

    /// <summary>Before the drop: only what was dragged; nothing is asked of the server.</summary>
    private List<DragItem> Dragged()
    {
        var items = new List<DragItem>(_entries.Count);
        foreach (FileEntry entry in _entries)
        {
            // The server picks the name: one Windows could not hold is not offered
            // (the expansion after the drop says why), and none overruns cFileName.
            if (entry.Name.Length > MaxName || FileNames.WindowsProblem(entry.Name) is not null)
            {
                continue;
            }

            items.Add(new DragItem(entry.Name, entry.Kind == FileKind.Folder, entry.Size, entry.Changed, _files.Join(_folder, entry.Name)));
        }

        return items;
    }

    /// <summary>After the drop: everything inside the dragged folders, in the queue's rules.</summary>
    private List<DragItem> BuildExpanded()
    {
        var items = new List<DragItem>();
        var seen = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        _capped = false;
        _cappedName = null;
        // On the pool: a caller with a synchronization context (a test, or any
        // COM client that has one) must not deadlock on the awaits.
        try
        {
            Task.Run(async () =>
            {
                foreach (FileEntry entry in _entries)
                {
                    await AddAsync(entry, string.Empty, _folder, items, seen).ConfigureAwait(false);
                }
            }).GetAwaiter().GetResult();
        }
        finally
        {
            Listing?.Invoke(null);
        }

        // Stopped or over the cap: the drop copies nothing, and the skip line
        // says why (vetting G-9).
        return _stopped || HasEnded || _capped ? [] : items;
    }

    private async Task AddAsync(
        FileEntry entry,
        string relativeFolder,
        string folderPath,
        List<DragItem> items,
        Dictionary<string, HashSet<string>> seen)
    {
        // The walk stops when the drag ended or the cap is reached; a folder of
        // a million files must not be walked to its end (vetting G-9).
        if (_stopped || HasEnded || _capped)
        {
            return;
        }

        if (items.Count >= MaxDragItems)
        {
            // The tab's status line says so, first and on its own (vetting R45-8).
            _capped = true;
            _cappedName = relativeFolder.Length == 0 ? entry.Name : relativeFolder.Split('\\')[0];
            return;
        }

        string name = relativeFolder.Length == 0 ? entry.Name : relativeFolder + "\\" + entry.Name;
        if (FileNames.WindowsProblem(entry.Name) is { } problem)
        {
            Skip(name, problem);
            return;
        }

        if (name.Length > 259)
        {
            Skip(name, "the path is too long");
            return;
        }

        if (!seen.TryGetValue(relativeFolder, out HashSet<string>? names))
        {
            names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            seen[relativeFolder] = names;
        }

        if (!names.Add(entry.Name))
        {
            Skip(name, "already there");
            return;
        }

        switch (entry.Kind)
        {
            case FileKind.Link:
                if (relativeFolder.Length > 0)
                {
                    Skip(name, "a link");
                    return;
                }

                if (await _files.ResolveLinkAsync(folderPath + "/" + entry.Name, entry, problem => Skip(problem), Channel()).ConfigureAwait(false) is { } link)
                {
                    AddFile(link.Entry, link.Path);
                }

                return;

            case FileKind.Folder:
                string childFolder = relativeFolder.Length == 0 ? entry.Name : relativeFolder + "\\" + entry.Name;
                string childPath = _files.Join(folderPath, entry.Name);
                RaiseListing(childPath);
                IReadOnlyList<FileEntry> children;
                try
                {
                    children = await _files.ListAsync(childPath, Channel(), CancellationToken.None).ConfigureAwait(false);
                }
                catch (SftpPermissionDeniedException)
                {
                    Skip(name, "cannot be read");
                    return;
                }
                catch (SftpPathNotFoundException)
                {
                    Skip(name, "cannot be read");
                    return;
                }

                items.Add(new DragItem(name, true, 0, entry.Changed, folderPath));
                foreach (FileEntry child in children)
                {
                    await AddAsync(child, childFolder, childPath, items, seen).ConfigureAwait(false);
                }

                return;

            case FileKind.File:
                AddFile(entry, _files.Join(folderPath, entry.Name));
                return;

            default:
                Skip(name, "not a file");
                return;
        }

        void AddFile(FileEntry file, string path)
        {
            if (file.Size == 0 && CopyQueue.IsMadeUp(path, 0))
            {
                // Explorer would be told of 0 bytes, and an empty file would arrive without a word.
                Skip(name, CopyQueue.NoTrueSize);
                return;
            }

            items.Add(new DragItem(name, false, file.Size, file.Changed, path));
        }
    }

    private void Skip(string name, string reason)
    {
        lock (_gate)
        {
            _skipped.Add(new CopyProblem(name, reason));
        }
    }

    private void Skip(CopyProblem problem)
    {
        lock (_gate)
        {
            _skipped.Add(problem);
        }
    }

    private const int MaxName = 259;

    private static IntPtr Descriptor(List<DragItem> items)
    {
        int size = 4 + (EntrySize * items.Count);
        IntPtr handle = Marshal.AllocHGlobal(size);
        // One clear for the whole descriptor, not 592 bytes an entry (vetting G-9),
        // and no unsafe code for it (vetting R126-9).
        RtlZeroMemory(handle, (nuint)size);
        Marshal.WriteInt32(handle, items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            DragItem item = items[i];
            IntPtr entry = handle + 4 + (EntrySize * i);

            // A server may not tell the time: then Explorer is given none, and the file has the time of the copy.
            bool timed = item.Changed != DateTime.MinValue;
            int flags = unchecked((int)0x80000000) | 0x4 | (timed ? 0x20 : 0) | 0x4000 | (item.Folder ? 0 : 0x40);
            Marshal.WriteInt32(entry, flags);
            Marshal.WriteInt32(entry, 36, item.Folder ? 0x10 : 0x80);
            Marshal.WriteInt64(entry, 56, timed ? item.Changed.ToFileTimeUtc() : 0);
            Marshal.WriteInt32(entry, 64, (int)(item.Size >> 32));
            Marshal.WriteInt32(entry, 68, (int)(item.Size & 0xFFFFFFFF));
            // cFileName is WCHAR[260]: at most 259 and the zero the clear left.
            for (int c = 0; c < Math.Min(item.Name.Length, MaxName); c++)
            {
                Marshal.WriteInt16(entry, 72 + (c * 2), item.Name[c]);
            }
        }

        return handle;
    }

    private sealed record DragItem(string Name, bool Folder, long Size, DateTime Changed, string Path);

    /// <summary>One file's stream: opened on the first read, read on a background thread.</summary>
    [ComVisible(true)]
    private sealed class FileContents(ServerDrag owner, DragItem item) : StandardOleMarshalObject, IStream
    {
        private readonly object _gate = new();
        private SftpFileStream? _stream;
        private long _size = -1;
        private long _position;

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int got;
            try
            {
                got = Fill(pv, cb);
            }
            catch (COMException)
            {
                throw;
            }
            catch (SftpPermissionDeniedException)
            {
                throw new COMException("", unchecked((int)0x80030005));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new COMException("", unchecked((int)0x8003001E));
            }

            if (pcbRead != IntPtr.Zero)
            {
                Marshal.WriteInt32(pcbRead, got);
            }
        }

        public void Write(byte[] pv, int cb, IntPtr pcbWritten) =>
            throw new COMException("", unchecked((int)0x80030005));

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            lock (_gate)
            {
                _position = dwOrigin switch
                {
                    0 => dlibMove,
                    1 => _position + dlibMove,
                    2 => Math.Max(0, (_size < 0 ? item.Size : _size) + dlibMove),
                    _ => _position,
                };
                _stream?.Seek(_position, SeekOrigin.Begin);
            }

            if (plibNewPosition != IntPtr.Zero)
            {
                Marshal.WriteInt64(plibNewPosition, _position);
            }
        }

        public void SetSize(long libNewSize)
        {
        }

        public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) =>
            throw new COMException("", unchecked((int)0x80004001));

        public void Commit(int grfCommitFlags)
        {
        }

        public void Revert()
        {
        }

        public void LockRegion(long libOffset, long cb, int dwLockType)
        {
        }

        public void UnlockRegion(long libOffset, long cb, int dwLockType)
        {
        }

        public void Stat(out STATSTG pstatstg, int grfStatFlag)
        {
            lock (_gate)
            {
                pstatstg = new STATSTG { type = 2, cbSize = _size < 0 ? item.Size : _size };
            }
        }

        public void Clone(out IStream ppstm)
        {
            ppstm = null!;
            throw new COMException("", unchecked((int)0x80004001));
        }

        private int Fill(byte[] buffer, int count)
        {
            if (!owner.Dropped || owner._stopped || owner.HasEnded)
            {
                throw new COMException("", unchecked((int)0x80030005));
            }

            if (_size >= 0 && _position >= _size)
            {
                // The whole file has been read: a later read is 0, and the file
                // is not opened again (Explorer may read once more).
                return 0;
            }

            lock (_gate)
            {
                if (_stream is null)
                {
                    (_stream, _size) = owner.OpenStream(item.Path);
                    owner.StartPace();
                    if (_position > 0)
                    {
                        _stream.Seek(_position, SeekOrigin.Begin);
                    }
                }

                try
                {
                    int got = 0;
                    while (got < count && _position < _size)
                    {
                        int want = (int)Math.Min(count - got, _size - _position);
                        int read = _stream.Read(buffer, got, want);
                        if (read <= 0)
                        {
                            throw new COMException("", unchecked((int)0x8003001E));
                        }

                        got += read;
                        _position += read;
                        _stream.MaxReadAhead = Math.Max(2, owner.PaceLimit / (32 * 1024));
                    }

                    if (_position >= _size)
                    {
                        // The whole file has been read: close it now, so a large
                        // folder never holds more than a few open at a time.
                        _stream.Dispose();
                        _stream = null;
                    }

                    return got;
                }
                catch
                {
                    _stream?.Dispose();
                    _stream = null;
                    throw;
                }
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClipboardFormatW")]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC enumerator);

    [DllImport("kernel32.dll")]
    private static extern void RtlZeroMemory(IntPtr destination, nuint length);
}

/// <summary>The async half of a data object (Windows' <c>IDataObjectAsyncCapability</c>).</summary>
[ComImport]
[Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectAsyncCapability
{
    void SetAsyncMode(int on);

    void GetAsyncMode(out int on);

    void StartOperation(IntPtr border);

    void InOperation(out int on);

    void EndOperation(int hr, IntPtr border, uint effects);
}

#pragma warning restore CA2201
