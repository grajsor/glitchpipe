using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

/// <summary>
/// Keeps Windows from going to sleep by itself (PLAN.md 7.1). The screen may still go dark, the lid and the buttons
/// work as always, and on battery Windows may end this early. It ends with <see cref="Dispose"/> or with the app,
/// however that ends. If Windows refuses, nothing changes.
/// </summary>
internal sealed class AwakeRequest : IDisposable
{
    private const uint SimpleString = 1;
    private const int SystemRequired = 1;

    private readonly SafeFileHandle _request;
    private bool _stands;

    /// <param name="reason">Shown by <c>powercfg /requests</c>.</param>
    public AwakeRequest(string reason)
    {
        var context = new ReasonContext { Flags = SimpleString, Reason = reason };
        _request = PowerCreateRequest(ref context);
    }

    public bool Stands
    {
        get => _stands;
        set
        {
            if (value != _stands && !_request.IsInvalid)
            {
                _stands = value ? PowerSetRequest(_request, SystemRequired) : !PowerClearRequest(_request, SystemRequired);
            }
        }
    }

    public void Dispose()
    {
        Stands = false;
        _request.Dispose();
    }

    /// <summary>Windows' <c>REASON_CONTEXT</c>. The last two fields only make room for its other form.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Reason;
        public nint Unused;
        public nint UnusedToo;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest([In] ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle request, int type);
}
