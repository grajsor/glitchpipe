using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class LocalFilesTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-local-files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [TestMethod]
    public void The_top_is_the_drives()
    {
        var files = new LocalFiles();
        string folder = _directory;
        while (files.Parent(folder) is { } parent)
        {
            folder = parent;
        }

        Assert.AreEqual(string.Empty, folder, "the drives are the top");
        Assert.IsNull(files.Parent(string.Empty), "above the drives there is nothing");
        IReadOnlyList<FileEntry> drives = files.ListAsync(string.Empty).GetAwaiter().GetResult();
        Assert.IsTrue(drives.Any(drive => drive.Name == @"C:\"), string.Join(", ", drives.Select(drive => drive.Name)));
        Assert.AreEqual(FileKind.Folder, drives.Single(drive => drive.Name == @"C:\").Kind);
    }

    internal static void MakeJunction(string link, string target)
    {
        using Process? process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        });
        Assert.IsNotNull(process);
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
    }

    [TestMethod]
    public void A_junction_is_a_link()
    {
        string target = Path.Combine(_directory, "target");
        string link = Path.Combine(_directory, "link");
        Directory.CreateDirectory(target);
        MakeJunction(link, target);

        var files = new LocalFiles();
        IReadOnlyList<FileEntry> entries = files.ListAsync(_directory).GetAwaiter().GetResult();
        Assert.AreEqual(FileKind.Link, entries.Single(entry => entry.Name == "link").Kind, "the junction");
        Assert.AreEqual(FileKind.Folder, entries.Single(entry => entry.Name == "target").Kind, "the folder beside it");

        Assert.IsNotNull(LocalFiles.Entry(link)?.LinkTarget, "a live junction's target");
        Directory.Delete(link); // removes the junction, not its target
        Assert.IsNull(LocalFiles.Entry(link)?.LinkTarget, "a link that is gone has no target, and no exception");
    }

    /// <summary>
    /// A folder of the server that is also open on this PC, as a network drive: a move between the two would copy a
    /// file onto itself and then delete it (PLAN.md 7.1).
    /// </summary>
    [TestMethod]
    public async Task A_folder_open_on_both_sides_is_one_folder()
    {
        string other = Path.Combine(_directory, "other");
        Directory.CreateDirectory(other);
        string asked = string.Empty;
        Func<string, Task<bool>> ServerShows(string folder) => name =>
        {
            asked = name;
            return Task.FromResult(File.Exists(Path.Combine(folder, name)));
        };

        Assert.AreEqual(true, await CopyQueue.IsOneFolderAsync(other, ServerShows(other)), "the server shows the file made here");
        StringAssert.EndsWith(asked, ".shh-part", "a name the lists know as a part of a copy");
        Assert.AreEqual(false, await CopyQueue.IsOneFolderAsync(other, ServerShows(_directory)), "another folder does not");
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => CopyQueue.IsOneFolderAsync(other, _ => throw new TimeoutException()), "no answer is not a no");
        Assert.AreEqual(0, Directory.GetFileSystemEntries(other).Length, "the file is gone again each time");

        asked = string.Empty;
        Assert.IsNull(await CopyQueue.IsOneFolderAsync(Path.Combine(_directory, "missing"), ServerShows(other)), "no file can be made here: nobody can tell");
        Assert.AreEqual(string.Empty, asked, "and the server is not asked");
    }

    [TestMethod]
    public async Task A_deleted_file_is_in_the_recycle_bin()
    {
        string file = Path.Combine(_directory, "recycled.txt");
        if (RecycleBinOff(_directory) is { } off)
        {
            // A person may turn the bin off for a drive (the build laptop's C:,
            // gate 678): Windows then deletes outright and there is nothing to find.
            Assert.Inconclusive($"can't check: {off}");
        }

        File.WriteAllText(file, "bye");
        string? recycled = null;
        try
        {
            Assert.IsNull(await RecycleBin.SendAsync(file, IntPtr.Zero), "the Recycle Bin took it");
            Assert.IsFalse(File.Exists(file), "the file is gone from the folder");

            recycled = await FindRecycledAsync(file);
            Assert.IsNotNull(recycled, "the Recycle Bin has the file");
        }
        finally
        {
            DeleteRecycled(recycled);
        }
    }

    /// <summary>Where the Recycle Bin keeps <paramref name="file"/>, a full path; null when it does not have it.</summary>
    internal static async Task<string?> FindRecycledAsync(string file)
    {
        var found = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null)
                {
                    found.SetResult(null);
                    return;
                }

                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic bin = shell.Namespace(10);
                dynamic items = bin.Items();
                // Newest first, stopping at this test's own file: the
                // user's bin can hold thousands of older items. An item is
                // matched by its full original path, read from its $I file,
                // never by its displayed name (which drops a known
                // extension); one with no DeletedFrom is not ours (vetting M-16).
                int count = (int)items.Count;
                for (int i = count - 1; i >= 0; i--)
                {
                    dynamic item = items.Item(i);
                    if (item.ExtendedProperty("System.Recycle.DeletedFrom") is not string from ||
                        !string.Equals(from.TrimEnd('\\'), Path.GetDirectoryName(file), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string path = (string)item.Path;
                    if (string.Equals(OriginalPath(path), file, StringComparison.OrdinalIgnoreCase))
                    {
                        found.SetResult(path);
                        return;
                    }
                }

                found.SetResult(null);
            }
            catch (Exception ex)
            {
                found.SetException(ex);
            }
        });
        // A background thread: a lookup that stalls past the 30 s fails
        // the test and cannot keep the test host alive.
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "the Recycle Bin lookup finished");
        return await found.Task;
    }

    /// <summary>Takes one item, as <see cref="FindRecycledAsync"/> found it, out of the Recycle Bin for good.</summary>
    internal static void DeleteRecycled(string? recycled)
    {
        if (recycled is { } path)
        {
            string folder = Path.GetDirectoryName(path)!;
            string name = Path.GetFileName(path);
            File.Delete(path);
            if (name.StartsWith("$R", StringComparison.Ordinal))
            {
                string icon = Path.Combine(folder, "$I" + name[2..]);
                if (File.Exists(icon))
                {
                    File.Delete(icon);
                }
            }
        }
    }

    /// <summary>
    /// The full original path a Recycle Bin item was deleted from, read from
    /// the <c>$I</c> file beside its <c>$R</c> file, or null when there is none:
    /// version 1 holds a fixed 260-character path at byte 24, version 2 a
    /// character count at 24 and the path at 28.
    /// </summary>
    private static string? OriginalPath(string recycled)
    {
        string name = Path.GetFileName(recycled);
        if (!name.StartsWith("$R", StringComparison.Ordinal))
        {
            return null;
        }

        string info = Path.Combine(Path.GetDirectoryName(recycled)!, "$I" + name[2..]);
        if (!File.Exists(info))
        {
            return null;
        }

        byte[] bytes = File.ReadAllBytes(info);
        if (bytes.Length < 28)
        {
            return null;
        }

        long version = BitConverter.ToInt64(bytes, 0);
        int start = version == 2 ? 28 : 24;
        int chars = version == 2 ? BitConverter.ToInt32(bytes, 24) : 260;
        int length = Math.Min(chars * 2, bytes.Length - start);
        return length <= 0 ? null : System.Text.Encoding.Unicode.GetString(bytes, start, length).TrimEnd('\0');
    }

    /// <summary>
    /// Why Windows would delete outright in <paramref name="folder"/>'s drive
    /// instead of using the Recycle Bin, or null when the bin is on.
    /// </summary>
    private static string? RecycleBinOff(string folder)
    {
        const string policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        foreach (Microsoft.Win32.RegistryKey hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            using Microsoft.Win32.RegistryKey? key = hive.OpenSubKey(policies);
            if (key?.GetValue("NoRecycleFiles") is int policy && policy != 0)
            {
                return "the NoRecycleFiles policy turns the Recycle Bin off";
            }
        }

        string root = Path.GetPathRoot(Path.GetFullPath(folder))!;
        var volume = new char[64];
        if (!GetVolumeNameForVolumeMountPoint(root, volume, volume.Length))
        {
            return null;
        }

        string name = new string(volume).TrimEnd('\0');                            // \\?\Volume{guid}\
        string guid = name[(name.IndexOf('{'))..].TrimEnd('\\');
        using Microsoft.Win32.RegistryKey? bin = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{guid}");
        return bin?.GetValue("NukeOnDelete") is int nuke && nuke != 0
            ? $"the Recycle Bin is off for {root.TrimEnd('\\')} (\"Don't move files to the Recycle Bin\")"
            : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, [Out] char[] volumeName, int length);
}
