using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

/// <summary>
/// Takes over <c>%APPDATA%\ssh</c> and <c>%LOCALAPPDATA%\ssh</c> from versions up to 261227.1 (PLAN.md 4.7). The first
/// is renamed, with a link at its old name for older versions. To be removed later (FUTURE.md).
/// </summary>
internal static class OldFolders
{
    /// <summary>Whether the old name is that link.</summary>
    internal static bool IsLink(AppRoots roots) => LeadsTo(roots.OldRoaming, roots.Roaming);

    /// <summary>
    /// Returns the settings folder in %APPDATA%. <paramref name="found"/> is the folder that has the settings; if it is
    /// the old one, it gets the new name if it can.
    /// </summary>
    internal static string TakeOver(AppRoots roots, string found)
    {
        if (!AppFolders.Same(found, roots.OldRoaming))
        {
            if (AppFolders.Look(found) != AppFolders.Held.Nothing)
            {
                MendLink(roots);
            }

            return found;
        }

        // No link can be made on a server, and a folder that cannot be read now is left alone.
        return IsOnServer(found) || AppFolders.Look(found) == AppFolders.Held.Unknown ? found : Rename(roots);
    }

    private static string Rename(AppRoots roots)
    {
        string old = roots.OldRoaming, now = roots.Roaming;
        try
        {
            // The link is made first, so that nothing is renamed where no link can be made.
            SettingsMove.AtStep?.Invoke("make link");
            MakeLink(LinkToBe(roots), now);
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            return old;
        }

        long begun = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                // An older version that saves waits for these locks, and then finds the link.
                string[] names = [.. AppFile.InSettingsFolder, .. AppFile.OfThisPc, .. Directory.EnumerateFiles(old, "tabs-*.json").Select(path => Path.GetFileName(path))];
                using IDisposable locks = AppFolders.LockAll(names.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => Path.Combine(old, name)), SafeFile.HeldFileWait);
                if (Directory.Exists(now))
                {
                    SettingsMove.AtStep?.Invoke("new folder aside");
                    if (new DirectoryInfo(now).LinkTarget is not null || Directory.EnumerateFileSystemEntries(now).Any())
                    {
                        Directory.Move(now, AppFolders.NewFolderBefore(now)); // it has lists only, or it would have been the one; or it is the user's own link
                    }
                    else
                    {
                        Directory.Delete(now);
                    }
                }

                SettingsMove.AtStep?.Invoke("rename");
                Directory.Move(old, now);
                PlaceLink(roots);
                return now;
            }
            catch (Exception ex) when (AppFolders.IsFault(ex))
            {
                // Another copy has a file open for a moment. If it stays open, the next start tries again.
                if (System.Diagnostics.Stopwatch.GetElapsedTime(begun) > SafeFile.HeldFileWait)
                {
                    TryDelete(LinkToBe(roots), now);
                    return old;
                }

                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Gives the link that was made the old name. Never throws: without the link nothing is lost, and the next start
    /// tries again.
    /// </summary>
    private static void PlaceLink(AppRoots roots)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                SettingsMove.AtStep?.Invoke("place link");
                if (Directory.Exists(roots.OldRoaming))
                {
                    // An older version that wanted to save just now has made the folder anew.
                    Gather(roots);
                    Directory.Delete(roots.OldRoaming);
                }

                Directory.Move(LinkToBe(roots), roots.OldRoaming);
                return;
            }
            catch (Exception ex) when (AppFolders.IsFault(ex))
            {
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>
    /// For what an older version saved between the two renames. Of two files with one name, the newer counts and the
    /// other is put aside.
    /// </summary>
    private static void Gather(AppRoots roots)
    {
        foreach (string late in Directory.GetFiles(roots.OldRoaming))
        {
            string here = Path.Combine(roots.Roaming, Path.GetFileName(late));
            if (File.Exists(here))
            {
                string aside = Directory.CreateDirectory(AppFolders.NewFolderBefore(roots.Roaming)).FullName;
                string loser = File.GetLastWriteTimeUtc(late) > File.GetLastWriteTimeUtc(here) ? here : late;
                File.Move(loser, Path.Combine(aside, Path.GetFileName(late)));
            }

            if (File.Exists(late))
            {
                File.Move(late, here);
            }
        }
    }

    /// <summary>An interrupted start or a cleaner can leave the settings without the link.</summary>
    internal static void MendLink(AppRoots roots)
    {
        try
        {
            if (IsOnServer(roots.OldRoaming))
            {
                return;
            }

            if (Path.Exists(roots.OldRoaming) || new DirectoryInfo(roots.OldRoaming).LinkTarget is not null)
            {
                TryDelete(LinkToBe(roots), roots.Roaming);
                return;
            }

            MakeLink(LinkToBe(roots), roots.Roaming);
            Directory.Move(LinkToBe(roots), roots.OldRoaming);
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            // Only an older version needs it.
        }
    }

    /// <summary>For when the settings leave %APPDATA%: an older version then begins anew there.</summary>
    internal static void DropLink(AppRoots roots) => TryDelete(roots.OldRoaming, roots.Roaming);

    private static string LinkToBe(AppRoots roots) => roots.OldRoaming + ".link";

    /// <summary>Deletes the link itself, never a folder with something in it.</summary>
    private static void TryDelete(string link, string target)
    {
        try
        {
            if (LeadsTo(link, target))
            {
                Directory.Delete(link);
            }
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            // A link that stays leads to where the files are, or to nothing.
        }
    }

    /// <summary>
    /// Takes what an earlier start left in another folder: %LOCALAPPDATA%\ssh, or this version's own there (used before
    /// the exe's folder could be, or after an early crash).
    /// </summary>
    internal static void TakeLocal(AppRoots roots)
    {
        CopyOfThisPc();
        foreach (string from in Earlier(roots))
        {
            CrashReport.TakeFrom(from);
            UnsentEditStore.TakeFrom(Path.Combine(from, "edit"));
        }

        s_earlier = [.. Earlier(roots)];
        s_old = roots.OldLocal;
    }

    private static IEnumerable<string> Earlier(AppRoots roots) =>
        new[] { roots.OldLocal, roots.Local }.Where(folder => !AppFolders.Same(folder, AppFolders.Local) && Directory.Exists(folder));

    private static string[] s_earlier = [];
    private static string? s_old;

    /// <summary>Folders that can hold copies of server files from an earlier start.</summary>
    internal static IEnumerable<string> EarlierEdits => s_earlier.Select(folder => Path.Combine(folder, "edit"));

    /// <summary>
    /// Window places and last tabs are copied, not moved: older versions and other copies of the exe still use them.
    /// window.json goes last, so its presence means all are here.
    /// </summary>
    private static void CopyOfThisPc()
    {
        string from = AppFolders.Settings, to = AppFolders.Local;
        if (AppFolders.Same(from, to) || File.Exists(Path.Combine(to, AppFile.OfThisPc[^1])))
        {
            return;
        }

        foreach (string name in (string[])[$"tabs-{SingleInstance.ThisExe}.json", .. AppFile.OfThisPc])
        {
            string source = Path.Combine(from, name), target = Path.Combine(to, name);
            string temp = Path.Combine(to, $".{name}.{Guid.NewGuid():N}.tmp");
            long begun = System.Diagnostics.Stopwatch.GetTimestamp();
            while (File.Exists(source) && !File.Exists(target))
            {
                try
                {
                    SettingsMove.AtStep?.Invoke($"local {name}");
                    Directory.CreateDirectory(to);
                    File.Copy(source, temp);
                    File.SetAttributes(temp, FileAttributes.Normal);
                    File.Move(temp, target);
                    break;
                }
                catch (Exception ex) when (AppFolders.IsFault(ex))
                {
                    TryDeleteFile(temp);
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(begun) > SafeFile.HeldFileWait)
                    {
                        break;
                    }

                    Thread.Sleep(50);
                }
            }
        }
    }

    /// <summary>
    /// Call off the window's thread (walks folders). Removes old downloads, week-old unlisted copies of server files,
    /// and the old folder once empty, unless an older version still runs.
    /// </summary>
    internal static void Tidy()
    {
        // If either list cannot be read, any copy may be on it, so nothing is removed.
        if (UnsentEditStore.TryRead() is not { } unsent)
        {
            return;
        }

        foreach (string folder in s_earlier)
        {
            bool old = AppFolders.Same(folder, s_old);
            if (old && IsOldVersionRunningIn(folder))
            {
                continue;
            }

            string edits = Path.Combine(folder, "edit"), views = Path.Combine(folder, "view");
            if (UnsentEditStore.CopiesIn(edits) is { } listed)
            {
                ServerEdits.CleanOld(edits, TimeSpan.FromDays(7), [.. unsent.Select(edit => edit.Copy), .. listed]);
            }

            ServerEdits.CleanOld(views, TimeSpan.FromDays(7));
            if (!old)
            {
                continue; // this version's folder, which another copy of the exe may use
            }

            string updates = Path.Combine(folder, "updates");
            UpdateCheck.PruneUpdates(updates, null);
            foreach (string empty in (string[])[updates, edits, views, folder])
            {
                AppFolders.DeleteIfEmpty(empty);
            }
        }
    }

    /// <summary>An older version runs: it says so in a file only.</summary>
    internal static bool IsOldVersionRunning(AppRoots roots) => IsOldVersionRunningIn(roots.OldLocal);

    private static bool IsOldVersionRunningIn(string folder)
    {
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "running-*.txt").Any(RunMark.IsOfRunning);
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            return true; // an older version is writing its file just now
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (AppFolders.IsFault(ex))
        {
            // Left for the next start.
        }
    }

    private static bool IsOnServer(string folder) =>
        Path.GetPathRoot(Path.GetFullPath(folder)) is not [var letter, ':', ..] || new DriveInfo($"{letter}").DriveType == DriveType.Network;

    private static bool LeadsTo(string link, string folder)
    {
        try
        {
            return new DirectoryInfo(link).LinkTarget is { } target && AppFolders.Same(target, folder);
        }
        catch (Exception ex) when (AppFolders.IsFault(ex) || ex is ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Makes a junction, which needs no rights; a symbolic link would need an administrator.</summary>
    internal static void MakeLink(string link, string target)
    {
        _ = Directory.CreateDirectory(link);
        target = Path.GetFullPath(target); // it is written into the link as it is
        const uint write = 0x40000000, open = 3, itself = 0x02200000; // GENERIC_WRITE, OPEN_EXISTING, BACKUP_SEMANTICS | OPEN_REPARSE_POINT
        const uint setReparsePoint = 0x000900A4;
        byte[] to = Encoding.Unicode.GetBytes($@"\??\{target}");
        byte[] shown = Encoding.Unicode.GetBytes(target);

        // REPARSE_DATA_BUFFER for a mount point: tag, length, the two names' places, then each name with its zero.
        byte[] data = new byte[16 + to.Length + 2 + shown.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xA0000003);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)(data.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)to.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(to.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)shown.Length);
        to.CopyTo(data, 16);
        shown.CopyTo(data, 16 + to.Length + 2);

        using SafeFileHandle handle = CreateFileW(link, write, 0, 0, open, itself, 0);
        if (handle.IsInvalid || !DeviceIoControl(handle, setReparsePoint, data, data.Length, 0, 0, out _, 0))
        {
            var error = new Win32Exception();
            handle.Dispose();
            AppFolders.DeleteIfEmpty(link);
            throw error;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint how, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] data, int length, nint answer, int room, out int returned, nint overlapped);
}
