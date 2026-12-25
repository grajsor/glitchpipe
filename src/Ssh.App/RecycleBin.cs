using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Ssh.App;

/// <summary>Windows' Recycle Bin. Null when it is there, else why not.</summary>
public static class RecycleBin
{
    private const uint Delete = 3;
    private const ushort AllowUndo = 0x0040;
    private const ushort NoConfirmation = 0x0010;
    private const ushort NoErrorUi = 0x0400;
    private const ushort Silent = 0x0004;
    private const ushort WarnBeforePermanent = 0x4000;

    // The shell answers with Windows' own numbers, but for a few of its own from 0x71 on that mean something else there
    // (SHFileOperation's documentation).
    private const int AccessDenied = 5;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private const int ShellAccessDenied = 0x78;

    /// <summary>The reason when the shell asked (the Recycle Bin cannot take it) and was told no.</summary>
    public const string Declined = "not deleted";

    /// <summary>One path. What is gone already counts as sent, and what is still there never does.</summary>
    public static async Task<string?> SendAsync(string path, IntPtr owner)
    {
        string? reason = await SendManyAsync([path], owner).ConfigureAwait(false);
        return Went(path, reason) ? null : reason ?? Declined;
    }

    /// <summary>
    /// One shell operation for every path: a chunk of local deletes is one
    /// Recycle Bin call, not one thread and one call each (vetting F-5).
    /// Its answer is for all of them: <see cref="Went"/> tells of each.
    /// </summary>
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

        // SHFileOperation wants a double-null-terminated list; each path is
        // separated by a null and StringToHGlobalUni adds the final one.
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

    /// <summary>
    /// The shell's answer in words. It also calls an operation aborted that it broke off itself, without a question: so a
    /// reason that Windows gave goes first.
    /// </summary>
    internal static string? Reason(int result, bool aborted) => result switch
    {
        SharingViolation or LockViolation => "it is open in another program",
        AccessDenied or ShellAccessDenied => "Windows does not allow it",
        _ when aborted => Declined,
        0 => null,
        _ => $"Windows could not delete it ({result})",
    };

    /// <summary>
    /// Whether a name went in a call that ended with <paramref name="reason"/>: never while it is there, and after a
    /// failure only when Windows says that there is no such name. Of a drive or share that is gone itself nobody can tell.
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
