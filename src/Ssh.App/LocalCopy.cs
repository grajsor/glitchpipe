using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

internal static class LocalCopy
{
    /// <summary>The access rules of a file that is to be replaced (<see cref="RulesOf"/>).</summary>
    internal sealed record OldRules(string Path, byte[] Descriptor, bool Write);

    private const uint CopyFileFailIfExists = 0x00000001;
    private const uint CopyFileAllowDecryptedDestination = 0x00000008;
    private const uint MoveFileReplaceExisting = 0x00000001;
    private const int ErrorNotSameDevice = 17;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorInsufficientBuffer = 122;
    private const uint DaclInformation = 0x4;
    private const int HResultInvalidFunction = unchecked((int)0x80070001);
    private const int HResultNotSupported = unchecked((int)0x80070032);
    private const int HResultOfWin32 = unchecked((int)0x80070000);
    private const uint CreateFileFlagBackupSemantics = 0x02000000;
    private const uint CreateFileFlagOpenReparsePoint = 0x00200000;
    private const int FileAttributeTagInfo = 9;
    private const int FileBasicInfo = 0;
    private const uint OpenExisting = 3;
    private const uint FileShareReadWriteDelete = 0x1 | 0x2 | 0x4;
    private const uint AccessDelete = 0x00010000;
    private const uint AccessWrite = 0x40000000;

    /// <summary>
    /// CopyFileExW to a name that does not exist, which gets <paramref name="rules"/> before its first byte.
    /// <paramref name="progress"/> returns false to stop. Copied is false when stopped.
    /// </summary>
    public static Task<(bool Copied, bool RulesKept)> CopyAsync(string source, string destination, OldRules? rules, Func<long, bool> progress)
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

    private static bool Copy(string source, string destination, OldRules? rules, Func<long, bool> progress, out bool rulesKept)
    {
        bool stopped = false;
        bool started = false;
        bool kept = rules is null;
        CopyProgressRoutine routine = (_, totalBytesTransferred, _, _, _, _, _, written, _) =>
        {
            // The first call comes when the new file is made and still empty, and
            // Windows lets nobody else open it until it is whole.
            if (!started)
            {
                started = true;
                using var open = new SafeFileHandle(written, ownsHandle: false);
                kept |= rules is not null && KeepRules(destination, open, rules);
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
    /// The access rules of the file at <paramref name="path"/> that a copy is to replace (PLAN.md 7.1); null when there is
    /// no file, and when the drive has no such rules. For a link, those of the file it leads to: they say who could read it here.
    /// </summary>
    /// <param name="write">The part file is also opened by its name to write: CopyFileExW does for a file's other streams, a move for its flush.</param>
    /// <param name="kept">False when this user may not read them.</param>
    public static OldRules? RulesOf(string path, bool write, out bool kept)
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

            bool link = (file.Attributes & FileAttributes.ReparsePoint) != 0;
            if (link && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            {
                file = target;
            }

            string name = Extended(file.FullName);
            byte[]? rules = ReadRules((byte[] buffer, int size, out int needed) => GetFileSecurityW(name, DaclInformation, buffer, size, out needed), out int error);
            kept = error != ErrorAccessDenied;

            // A drive without rules answers with no list, which here would mean everybody: a link may lead to one.
            return rules is null || (link && new RawSecurityDescriptor(rules, 0).DiscretionaryAcl is null)
                ? null
                : new OldRules(name, rules, write);
        }
        catch (UnauthorizedAccessException)
        {
            kept = false;
            return null;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
        {
            return null; // the file is gone
        }
    }

    /// <summary>
    /// Gives the file at <paramref name="path"/>, which this app holds open as <paramref name="open"/> for itself alone, the
    /// rules of the file it is to replace, as they are; where they are the same already, as for most files, nothing is set.
    /// False when it cannot have them: Windows or the server refuses, or this user could not put a file with them in place.
    /// </summary>
    public static bool KeepRules(string path, SafeHandle open, OldRules old)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(old);
        string name = Extended(path);
        byte[]? now = ReadRules((byte[] buffer, int size, out int needed) => GetKernelObjectSecurity(open, DaclInformation, buffer, size, out needed), out _) ??
            ReadRules((byte[] buffer, int size, out int needed) => GetFileSecurityW(name, DaclInformation, buffer, size, out needed), out _);
        if (now is not null && SameRules(now, old.Descriptor))
        {
            return true;
        }

        using SafeFileHandle handle = CreateFileW(
            old.Path,
            old.Write ? AccessDelete | AccessWrite : AccessDelete,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        return (!handle.IsInvalid || Marshal.GetLastWin32Error() != ErrorAccessDenied) &&
            SetFileSecurityW(name, DaclInformation, old.Descriptor);
    }

    /// <summary>Whether the file has other access rules than a new one in its folder gets, or nobody can tell: an empty one is made beside it to see.</summary>
    public static bool HasOwnRules(string path)
    {
        try
        {
            string beside = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.shh-part");
            using var fresh = new FileStream(beside, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.DeleteOnClose);
            byte[]? its = Read(path, out int error);
            byte[]? folders = Read(beside, out int other);
            return its is null || folders is null ? error == ErrorAccessDenied || other == ErrorAccessDenied : !SameRules(its, folders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        static byte[]? Read(string file, out int error) =>
            ReadRules((byte[] buffer, int size, out int needed) => GetFileSecurityW(Extended(file), DaclInformation, buffer, size, out needed), out error);
    }

    /// <summary>The access list, and whether it takes its folder's rules; Windows' other marks say nothing about who may do what.</summary>
    private static bool SameRules(byte[] left, byte[] right)
    {
        var one = new RawSecurityDescriptor(left, 0);
        var other = new RawSecurityDescriptor(right, 0);
        return ((one.ControlFlags ^ other.ControlFlags) & ControlFlags.DiscretionaryAclProtected) == 0 &&
            Bytes(one.DiscretionaryAcl).AsSpan().SequenceEqual(Bytes(other.DiscretionaryAcl));

        static byte[]? Bytes(RawAcl? list)
        {
            if (list is null)
            {
                return null; // no list at all: everybody may do everything
            }

            byte[] bytes = new byte[list.BinaryLength];
            list.GetBinaryForm(bytes, 0);
            return bytes;
        }
    }

    private delegate bool SecurityReader(byte[] buffer, int size, out int needed);

    private static byte[]? ReadRules(SecurityReader read, out int error)
    {
        byte[] buffer = new byte[1024];
        for (int tries = 0; ; tries++)
        {
            if (read(buffer, buffer.Length, out int needed))
            {
                error = 0;
                return buffer;
            }

            error = Marshal.GetLastWin32Error();
            if (error != ErrorInsufficientBuffer || tries > 2)
            {
                return null;
            }

            buffer = new byte[needed];
        }
    }

    /// <summary>
    /// MoveFileExW without COPY_ALLOWED. False when the two are on different drives (error 17).
    /// </summary>
    public static bool TryMove(string source, string destination, bool replace)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        using IDisposable watchersLetGo = FolderWatcher.LetGo([source]);
        if (MoveFileExW(Extended(source), Extended(destination), replace ? MoveFileReplaceExisting : 0))
        {
            return true;
        }

        int error = Marshal.GetLastWin32Error();
        if (error == ErrorNotSameDevice)
        {
            return false;
        }

        throw new IOException(new Win32Exception(error).Message, HResultOfWin32 | error);
    }

    /// <summary>Whether the file may be moved away or deleted as far as it itself and its folder go.</summary>
    public static bool MayGo(string path)
    {
        using SafeFileHandle handle = CreateFileW(
            Extended(path),
            AccessDelete,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            CreateFileFlagBackupSemantics | CreateFileFlagOpenReparsePoint,
            IntPtr.Zero);
        return !handle.IsInvalid;
    }

    /// <summary>
    /// Whether a program has the file open, in whatever way, or runs it: when such a file is to be replaced Windows says only
    /// "access denied". For after that answer, not before: for the moment of the look nobody else can open the file.
    /// </summary>
    public static bool IsOpenElsewhere(string path)
    {
        using SafeFileHandle alone = CreateFileW(
            Extended(path),
            AccessWrite,
            0,
            IntPtr.Zero,
            OpenExisting,
            CreateFileFlagOpenReparsePoint,
            IntPtr.Zero);
        return alone.IsInvalid && Marshal.GetLastWin32Error() == ErrorSharingViolation;
    }

    /// <summary>What kind of reparse point the path is; 0 when it is none, or cannot be asked.</summary>
    public static uint ReparseTag(string path)
    {
        using SafeFileHandle handle = CreateFileW(
            Extended(path),
            0,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            CreateFileFlagBackupSemantics | CreateFileFlagOpenReparsePoint,
            IntPtr.Zero);
        return !handle.IsInvalid && GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out AttributeTag found, Marshal.SizeOf<AttributeTag>())
            ? found.Tag
            : 0;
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
    /// Whether a file made in the folder is at once where the drive keeps its files: so on Windows' own disks and shares.
    /// Others (rclone, SSHFS, WebDAV) may keep it back, and name themselves as their kind of drive;
    /// Windows' own WebDAV drives say "FAT", so an old FAT16 disk is not believed either.
    /// </summary>
    public static bool ShowsAtOnce(string folder)
    {
        using SafeFileHandle handle = CreateFileW(Extended(folder), 0, FileShareReadWriteDelete, IntPtr.Zero, OpenExisting, CreateFileFlagBackupSemantics, IntPtr.Zero);
        char[] kind = new char[64];
        return !handle.IsInvalid &&
            GetVolumeInformationByHandleW(handle, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, kind, (uint)kind.Length) &&
            new string(kind).TrimEnd('\0') is "NTFS" or "ReFS" or "exFAT" or "FAT32";
    }

    /// <summary>
    /// A file's name as its folder has it: Windows also finds it in another case, or by its short name. Of a link, the
    /// name that was asked for: the other way leads to the file behind it.
    /// </summary>
    public static string NameOnDisk(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                return Path.GetFileName(FinalPath(path));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The name it was asked by, then.
        }

        return Path.GetFileName(path);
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
    /// When an open file was last changed in any way, by Windows' own time for it: a program that writes into a file and
    /// puts the old time back does not put this one back. 0 when its drive has none.
    /// </summary>
    public static long ChangeTimeOf(Stream file) =>
        file is FileStream open && GetFileInformationByHandleEx(open.SafeFileHandle, FileBasicInfo, out BasicInfo found, Marshal.SizeOf<BasicInfo>())
            ? found.ChangeTime
            : 0;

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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSecurityW(string fileName, uint information, byte[] descriptor, int length, out int needed);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurityW(string fileName, uint information, byte[] descriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeHandle handle, uint information, byte[] descriptor, int length, out int needed);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public uint Attributes;
        public uint Tag;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTag found, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo found, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(
        SafeFileHandle file,
        [Out] char[]? volume,
        uint volumeCapacity,
        IntPtr serialNumber,
        IntPtr longestName,
        IntPtr flags,
        [Out] char[] kind,
        uint kindCapacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        [Out] char[] path,
        uint pathCapacity,
        uint flags);
}
