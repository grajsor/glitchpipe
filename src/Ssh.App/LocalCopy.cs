using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

internal static class LocalCopy
{
    private const uint CopyFileFailIfExists = 0x00000001;
    private const uint CopyFileAllowDecryptedDestination = 0x00000008;
    private const uint MoveFileReplaceExisting = 0x00000001;
    private const int ErrorNotSameDevice = 17;
    private const int HResultInvalidFunction = unchecked((int)0x80070001);
    private const int HResultNotSupported = unchecked((int)0x80070032);
    private const uint CreateFileFlagBackupSemantics = 0x02000000;
    private const uint OpenExisting = 3;
    private const uint FileShareReadWriteDelete = 0x1 | 0x2 | 0x4;

    /// <summary>
    /// CopyFileExW to a name that does not exist. <paramref name="progress"/> returns false to stop.
    /// False when stopped.
    /// </summary>
    public static Task<bool> CopyAsync(string source, string destination, Func<long, bool> progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(progress);
        return Task.Run(() => Copy(source, destination, progress));
    }

    private static bool Copy(string source, string destination, Func<long, bool> progress)
    {
        bool stopped = false;
        CopyProgressRoutine routine = (_, totalBytesTransferred, _, _, _, _, _, _, _) =>
        {
            if (stopped)
            {
                return CopyProgressResult.Cancel;
            }

            if (!progress(totalBytesTransferred))
            {
                stopped = true;
                return CopyProgressResult.Cancel;
            }

            return CopyProgressResult.Continue;
        };

        int cancel = 0;
        bool done = CopyFileExW(
            Extended(source),
            Extended(destination),
            routine,
            IntPtr.Zero,
            ref cancel,
            CopyFileFailIfExists | CopyFileAllowDecryptedDestination);
        int error = done ? 0 : Marshal.GetLastWin32Error();
        GC.KeepAlive(routine);
        if (done)
        {
            return !stopped;
        }

        if (stopped)
        {
            return false;
        }

        throw new IOException(new Win32Exception(error).Message);
    }

    /// <summary>
    /// MoveFileExW without COPY_ALLOWED. False when the two are on different drives (error 17).
    /// </summary>
    public static bool TryMove(string source, string destination, bool replace)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (MoveFileExW(Extended(source), Extended(destination), replace ? MoveFileReplaceExisting : 0))
        {
            return true;
        }

        int error = Marshal.GetLastWin32Error();
        if (error == ErrorNotSameDevice)
        {
            return false;
        }

        throw new IOException(new Win32Exception(error).Message);
    }

    /// <summary>
    /// The path with links, junctions and subst drives resolved (GetFinalPathNameByHandle).
    /// </summary>
    public static string FinalPath(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        using SafeFileHandle handle = CreateFileW(
            Extended(folder),
            0,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            CreateFileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        char[] buffer = new char[512];
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }

            buffer = new char[(int)length + 1];
        }
    }

    /// <summary>
    /// Flushes <paramref name="stream"/>'s bytes to the disk. A drive that cannot flush
    /// (invalid function or not supported) counts as done; any other failure throws.
    /// </summary>
    public static void FlushToDisk(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            stream.Flush(flushToDisk: true);
        }
        catch (IOException ex) when (ex.HResult is HResultInvalidFunction or HResultNotSupported)
        {
            // The drive has no flush to offer; the bytes it took are as far as they go.
        }
    }

    /// <summary>
    /// Flushes the file at <paramref name="path"/> to the disk. It is opened for writing
    /// with read, write and delete sharing, so that a program that shares it (a scanner,
    /// a sync client) does not stop a move that works today; a read-only file has the
    /// attribute taken off for the flush and put back, whatever happens.
    /// </summary>
    public static void FlushToDisk(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        FileAttributes attributes = File.GetAttributes(path);
        bool readOnly = (attributes & FileAttributes.ReadOnly) != 0;
        if (readOnly)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            FlushToDisk(stream);
        }
        finally
        {
            if (readOnly)
            {
                File.SetAttributes(path, attributes);
            }
        }
    }

    /// <summary>
    /// A long path in Windows' extended form, as .NET's own file calls make it: without it
    /// a path over 260 characters fails where Windows' long-path setting is off.
    /// </summary>
    private static string Extended(string path)
    {
        // 248: a folder's limit is shorter than a file's.
        if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return path;
        }

        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate CopyProgressResult CopyProgressRoutine(
        long totalFileSize,
        long totalBytesTransferred,
        long streamSize,
        long streamBytesTransferred,
        uint dwStreamNumber,
        CopyProgressCallbackReason dwCallbackReason,
        IntPtr hSourceFile,
        IntPtr hDestinationFile,
        IntPtr lpData);

    private enum CopyProgressResult : uint
    {
        Continue = 0,
        Cancel = 1,
        Stop = 2,
        Quiet = 3,
    }

    private enum CopyProgressCallbackReason : uint
    {
        ChunkFinished = 0,
        StreamSwitch = 1,
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExW(
        string source,
        string destination,
        CopyProgressRoutine progress,
        IntPtr data,
        ref int cancel,
        uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string source, string destination, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        [Out] char[] path,
        uint pathCapacity,
        uint flags);
}
