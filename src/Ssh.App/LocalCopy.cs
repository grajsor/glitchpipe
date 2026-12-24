using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

internal static class LocalCopy
{
    private const uint CopyFileFailIfExists = 0x00000001;
    private const uint CopyFileAllowDecryptedDestination = 0x00000008;
    private const uint MoveFileReplaceExisting = 0x00000001;
    private const int ErrorNotSameDevice = 17;
    private const int ErrorAccessDenied = 5;
    private const int HResultInvalidFunction = unchecked((int)0x80070001);
    private const int HResultNotSupported = unchecked((int)0x80070032);
    private const uint CreateFileFlagBackupSemantics = 0x02000000;
    private const uint OpenExisting = 3;
    private const uint FileShareReadWriteDelete = 0x1 | 0x2 | 0x4;
    private const uint AccessDelete = 0x00010000;
    private const uint AccessWrite = 0x40000000;

    /// <summary>
    /// CopyFileExW to a name that does not exist, which gets <paramref name="rules"/> before its first byte.
    /// <paramref name="progress"/> returns false to stop. Copied is false when stopped.
    /// </summary>
    public static Task<(bool Copied, bool RulesKept)> CopyAsync(string source, string destination, byte[]? rules, Func<long, bool> progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(progress);
        return Task.Run(() =>
        {
            bool copied = Copy(source, destination, rules, progress, out bool rulesKept);
            return (copied, rulesKept);
        });
    }

    private static bool Copy(string source, string destination, byte[]? rules, Func<long, bool> progress, out bool rulesKept)
    {
        bool stopped = false;
        bool started = false;
        bool kept = rules is null;
        CopyProgressRoutine routine = (_, totalBytesTransferred, _, _, _, _, _, _, _) =>
        {
            // The first call comes when the new file is made and still empty, and
            // Windows lets nobody else open it until it is whole.
            if (!started)
            {
                started = true;
                kept |= rules is not null && SetRules(destination, rules);
            }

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
        rulesKept = kept;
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
    /// The access rules of the file at <paramref name="path"/> that a copy is to replace, when it has rules of its own: it
    /// does not inherit, or not every rule is its folder's (PLAN.md 7.1). Null when it has none, when there is no file and
    /// when the drive has no such rules. For a link, those of the file it leads to: they say who could read it here.
    /// </summary>
    /// <param name="write">The part file is also opened by its name to write: CopyFileExW does for a file's other streams, a move for its flush.</param>
    /// <param name="kept">
    /// False when there are rules, or may be, that the part file cannot have: this user may not read them, or could not put
    /// a file with them in place, though the folder lets the old one be replaced.
    /// </param>
    public static byte[]? OwnRules(string path, bool write, out bool kept)
    {
        ArgumentNullException.ThrowIfNull(path);
        kept = true;
        try
        {
            var file = new FileInfo(Extended(path));
            if (!file.Exists)
            {
                return null;
            }

            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            {
                file = target;
            }

            FileSecurity security = file.GetAccessControl(AccessControlSections.Access);
            byte[] rules = security.GetSecurityDescriptorBinaryForm();
            if (!security.AreAccessRulesProtected &&
                new RawSecurityDescriptor(rules, 0).DiscretionaryAcl?.Cast<GenericAce>().Any(rule => !rule.IsInherited) != true)
            {
                return null;
            }

            using SafeFileHandle handle = CreateFileW(
                Extended(file.FullName),
                write ? AccessDelete | AccessWrite : AccessDelete,
                FileShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            kept = !handle.IsInvalid || Marshal.GetLastWin32Error() != ErrorAccessDenied;
            return kept ? rules : null;
        }
        catch (UnauthorizedAccessException)
        {
            kept = false;
            return null;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null; // the file is gone, or the drive does not know the question
        }
    }

    /// <summary>
    /// Gives the file at <paramref name="path"/>, which this app holds open for itself alone, the rules of
    /// <see cref="OwnRules"/>; the inherited ones are its own folder's. False when Windows or the server refuses.
    /// </summary>
    public static bool SetRules(string path, byte[] rules)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(rules);
        try
        {
            // A new object each time: one that was read, or was set once, sets nothing.
            var security = new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(rules, AccessControlSections.Access);
            new FileInfo(Extended(path)).SetAccessControl(security);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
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
