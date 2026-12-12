using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

#pragma warning disable CA2201 // COM interop must return the documented HRESULTs.

namespace Ssh.App;

/// <summary>This PC's rows as Windows' FileDrop, for ole32's drag (PLAN.md 7.1).</summary>
[ComVisible(true)]
internal sealed class LocalDrag : StandardOleMarshalObject, IDataObject, IDataObjectAsyncCapability
{
    private const short CfHDrop = 15;

    private readonly string[] _paths;
    private int _asyncMode = 1;
    private bool _inOperation;

    public LocalDrag(string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        if (format.cfFormat != CfHDrop || _paths.Length == 0)
        {
            throw new COMException("", unchecked((int)0x80040064));
        }

        medium.tymed = TYMED.TYMED_HGLOBAL;
        medium.unionmember = DropFiles();
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException("", unchecked((int)0x80040064));

    public int QueryGetData(ref FORMATETC format) =>
        _paths.Length > 0 && format.cfFormat == CfHDrop ? 0 : unchecked((int)0x80040064);

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        return 0x40130;
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) =>
        throw new COMException("", unchecked((int)0x80004001));

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        var formats = _paths.Length == 0
            ? []
            : new[]
            {
                new FORMATETC { cfFormat = CfHDrop, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL },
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

    void IDataObjectAsyncCapability.StartOperation(IntPtr border) => _inOperation = true;

    void IDataObjectAsyncCapability.InOperation(out int on) => on = _inOperation ? 1 : 0;

    void IDataObjectAsyncCapability.EndOperation(int hr, IntPtr border, uint effects) => _inOperation = false;

    /// <summary>The CF_HDROP payload: the DROPFILES header and the double-ended wide paths.</summary>
    private IntPtr DropFiles()
    {
        int chars = _paths.Sum(path => path.Length + 1) + 1;
        int size = 20 + (chars * 2);
        IntPtr handle = Marshal.AllocHGlobal(size);
        RtlZeroMemory(handle, (nuint)size); // one clear, not a byte at a time (vetting G-9)

        Marshal.WriteInt32(handle, 0, 20); // pFiles
        Marshal.WriteInt32(handle, 16, 1); // fWide
        int at = 20;
        foreach (string path in _paths)
        {
            for (int c = 0; c < path.Length; c++)
            {
                Marshal.WriteInt16(handle, at + (c * 2), path[c]);
            }

            at += (path.Length + 1) * 2;
        }

        return handle;
    }

    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC enumerator);

    [DllImport("kernel32.dll")]
    private static extern void RtlZeroMemory(IntPtr destination, nuint length);
}

#pragma warning restore CA2201
