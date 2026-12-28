using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Ssh.App;

/// <summary>Windows' Recycle Bin. Its methods return null on success, else why not.</summary>
public static class RecycleBin
{
    private const uint Delete = 3;
    private const ushort AllowUndo = 0x0040;
    private const ushort NoConfirmation = 0x0010;
    private const ushort NoErrorUi = 0x0400;
    private const ushort Silent = 0x0004;
    private const ushort WarnBeforePermanent = 0x4000;

    // The shell uses Windows' error numbers, but some of its own from 0x71 up mean something else (SHFileOperation's
    // docs).
    private const int AccessDenied = 5;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private const int ShellAccessDenied = 0x78;

    /// <summary>The reason when the shell asked (the Recycle Bin cannot take it) and was told no.</summary>
    public const string Declined = "not deleted";

    /// <summary>A path already gone counts as sent; one still there never does.</summary>
    public static async Task<string?> SendAsync(string path, IntPtr owner)
    {
        string? reason = await SendManyAsync([path], owner).ConfigureAwait(false);
        return Went(path, reason) ? null : reason ?? Declined;
    }

    /// <summary>One Recycle Bin call for all paths, not a thread and call each. Ask <see cref="Went"/> about each.</summary>
    public static Task<string?> SendManyAsync(IReadOnlyList<string> paths, IntPtr owner)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(Send(paths, owner));
            }
            catch (Exception ex)
            {
                done.SetResult(ex.Message);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    private static string? Send(IReadOnlyList<string> paths, IntPtr owner)
    {
        using IDisposable watchersLetGo = FolderWatcher.LetGo(paths);

        // A double-null-terminated list; StringToHGlobalUni adds the last null.
        IntPtr list = Marshal.StringToHGlobalUni(string.Join('\0', paths) + "\0");
        try
        {
            var operation = new ShFileOperation
            {
                hwnd = owner,
                wFunc = Delete,
                pFrom = list,
                fFlags = (ushort)(AllowUndo | NoConfirmation | NoErrorUi | Silent | WarnBeforePermanent),
            };
            int result = SHFileOperationW(ref operation);
            return Reason(result, operation.fAnyOperationsAborted);
        }
        finally
        {
            Marshal.FreeHGlobal(list);
        }
    }

    /// <summary>The shell also says "aborted" when it gave up by itself, so Windows' reason comes first.</summary>
    internal static string? Reason(int result, bool aborted) => result switch
    {
        SharingViolation or LockViolation => "it is open in another program",
        AccessDenied or ShellAccessDenied => "Windows does not allow it",
        _ when aborted => Declined,
        0 => null,
        _ => $"Windows could not delete it ({result})",
    };

    /// <summary>
    /// Never true while it is there; after a failure only when Windows says there is no such name. Nobody can tell for
    /// a drive or share that is gone.
    /// </summary>
    internal static bool Went(string path, string? reason)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return reason is null || Directory.Exists(Path.GetPathRoot(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return reason is null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOperation
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOperation operation);
}
