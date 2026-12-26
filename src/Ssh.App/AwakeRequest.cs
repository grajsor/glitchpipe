using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

/// <summary>
/// Asks Windows not to put the PC to sleep by itself (PLAN.md 7.1). The screen may go dark, the lid, the power button and
/// Sleep do what they always do, and on battery Windows may end it early. It is no setting of the PC: it goes with
/// <see cref="Dispose"/>, and with the app however that ends. Where Windows refuses it, nothing is different.
/// </summary>
internal sealed class AwakeRequest : IDisposable
{
    private const uint SimpleString = 1;
    private const int SystemRequired = 1;

    private readonly SafeFileHandle _request;
    private bool _stands;

    /// <param name="reason">What Windows shows to somebody who asks why the PC stays awake (<c>powercfg /requests</c>).</param>
    public AwakeRequest(string reason)
    {
        var context = new ReasonContext { Flags = SimpleString, Reason = reason };
        _request = PowerCreateRequest(ref context);
    }

    /// <summary>Whether it stands now.</summary>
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

    /// <summary>Windows' <c>REASON_CONTEXT</c>: the two last fields are only room for its other form.</summary>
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
