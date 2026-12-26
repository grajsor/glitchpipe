using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ssh.App;

/// <summary>
/// A typed password or passphrase, encrypted in this process's memory
/// (PLAN.md 7): Windows' <c>CryptProtectMemory</c> with
/// <c>CRYPTPROTECTMEMORY_SAME_PROCESS</c>, in a pinned buffer padded to its
/// 16-byte block; <see cref="Dispose"/> zeroes it. It spares a tab from keeping
/// readable text for as long as it is open. It does not promise that no
/// readable copy is left: the text comes in and goes out as a string, as
/// SSH.NET and WPF's password box need it, and a string stays in memory until
/// the garbage collector has reused its place.
/// </summary>
public sealed class ProtectedSecret : IDisposable
{
    private const int BlockSize = 16;
    private const uint SameProcess = 0x0; // CRYPTPROTECTMEMORY_SAME_PROCESS (0x1 is CROSS_PROCESS, review F054)

    private readonly byte[] _buffer;
    private readonly int _length;
    private bool _disposed;

    public ProtectedSecret(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int count = Encoding.UTF8.GetByteCount(value);
        _length = count;
        _buffer = GC.AllocateArray<byte>(Math.Max(BlockSize, Padded(count)), pinned: true);
        _ = Encoding.UTF8.GetBytes(value, _buffer);
        if (!CryptProtectMemory(_buffer, _buffer.Length, SameProcess))
        {
            // A failed protect never keeps the plain text.
            CryptographicOperations.ZeroMemory(_buffer);
            throw new CryptographicException(
                "CryptProtectMemory failed (" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")");
        }
    }

    /// <summary>The encrypted, padded buffer; internal so the test can prove it holds no plain text.</summary>
    internal byte[] Buffer => _buffer;

    /// <summary>The plain text, for the moment it is used: the unprotected copy of the buffer is zeroed, the string it gives is not.</summary>
    public string Reveal()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] copy = GC.AllocateArray<byte>(_buffer.Length, pinned: true);
        try
        {
            System.Buffer.BlockCopy(_buffer, 0, copy, 0, _buffer.Length);
            if (!CryptUnprotectMemory(copy, copy.Length, SameProcess))
            {
                throw new CryptographicException(
                    "CryptUnprotectMemory failed (" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")");
            }

            return Encoding.UTF8.GetString(copy, 0, _length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_buffer);
    }

    private static int Padded(int count) => ((count + BlockSize - 1) / BlockSize) * BlockSize;

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectMemory(byte[] data, int count, uint flags);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectMemory(byte[] data, int count, uint flags);
}
