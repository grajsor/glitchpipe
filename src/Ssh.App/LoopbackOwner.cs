using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>
/// Answers whether a loopback connection was made by this process, from
/// Windows' own TCP table (V4: a jump host's tunnel is for this app alone).
/// </summary>
internal static class LoopbackOwner
{
    private const int AfInet = 2;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint ErrorInsufficientBuffer = 122;

    /// <summary>
    /// True when <paramref name="client"/> is a connection this process made.
    /// Anything else — an IPv6 endpoint, no matching row, a failed call — is false.
    /// </summary>
    public static bool IsThisProcess(IPEndPoint client)
    {
        if (client.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        // The table keeps an address's four bytes in memory order, which is what
        // the DWORD's little-endian value holds on Windows.
        uint address = BinaryPrimitives.ReadUInt32LittleEndian(client.Address.GetAddressBytes());
        int size = 0;
        uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
        if (result != ErrorInsufficientBuffer || size < sizeof(int))
        {
            return false;
        }

        // The table grows between the size query and the read whenever another
        // connection opens; the failed read reports the size it needs, so try
        // again with that size a few times before refusing the client.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(table, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
                if (result == ErrorInsufficientBuffer)
                {
                    continue;
                }

                if (result != 0)
                {
                    return false;
                }

                int rows = Marshal.ReadInt32(table);
                int rowSize = Marshal.SizeOf<TcpRow>();
                for (int i = 0; i < rows; i++)
                {
                    var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(table, sizeof(int) + (i * rowSize)));

                    // The port is held in network byte order in the low 16 bits, so its
                    // two bytes read as a little-endian value are the port, swapped.
                    int port = BinaryPrimitives.ReverseEndianness((ushort)row.LocalPort);
                    if (row.LocalAddress == address &&
                        port == client.Port &&
                        row.OwningPid == (uint)Environment.ProcessId)
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        return false;
    }

    /// <summary>
    /// True when this process has an established IPv4 connection to
    /// <paramref name="remotePort"/> (the RDP control runs in this process).
    /// A failed read is true, so a caller that acts on false never acts on it.
    /// </summary>
    public static bool HasEstablishedTo(int remotePort, IReadOnlyCollection<IPAddress>? to = null)
    {
        // Another tab to the same port on another host is not this one (review
        // F062): with the host's IPv4 addresses, only a row to one of them counts.
        HashSet<uint>? addresses = to?.Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => BinaryPrimitives.ReadUInt32LittleEndian(address.GetAddressBytes()))
            .ToHashSet();
        if (addresses is { Count: 0 })
        {
            addresses = null;
        }

        const uint Established = 5;
        int size = 0;
        uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
        if (result != ErrorInsufficientBuffer || size < sizeof(int))
        {
            return true;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(table, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
                if (result == ErrorInsufficientBuffer)
                {
                    continue;
                }

                if (result != 0)
                {
                    return true;
                }

                int rows = Marshal.ReadInt32(table);
                int rowSize = Marshal.SizeOf<TcpRow>();
                for (int i = 0; i < rows; i++)
                {
                    var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(table, sizeof(int) + (i * rowSize)));
                    int port = BinaryPrimitives.ReverseEndianness((ushort)row.RemotePort);
                    if (row.State == Established && port == remotePort && row.OwningPid == (uint)Environment.ProcessId &&
                        (addresses is null || addresses.Contains(row.RemoteAddress)))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        return true;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint OwningPid;
    }
}
