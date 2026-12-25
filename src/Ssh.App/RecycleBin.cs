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

    /// <summary>The reason when the shell asked (the Recycle Bin cannot take it) and was told no.</summary>
    public const string Declined = "not deleted";

    public static Task<string?> SendAsync(string path, IntPtr owner) => SendManyAsync([path], owner);

    /// <summary>
    /// One shell operation for every path: a chunk of local deletes is one
    /// Recycle Bin call, not one thread and one call each (vetting F-5).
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
            if (operation.fAnyOperationsAborted)
            {
                return Declined;
            }

            return result == 0 ? null : $"Windows could not delete it ({result})";
        }
        finally
        {
            Marshal.FreeHGlobal(list);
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
