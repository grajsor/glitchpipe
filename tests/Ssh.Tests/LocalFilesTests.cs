using System.Diagnostics;
using System.IO;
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

    [TestMethod]
    public void A_junction_is_a_link()
    {
        string target = Path.Combine(_directory, "target");
        string link = Path.Combine(_directory, "link");
        Directory.CreateDirectory(target);
        using (Process? process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
               {
                   CreateNoWindow = true,
                   UseShellExecute = false,
                   RedirectStandardError = true,
                   RedirectStandardOutput = true,
               }))
        {
            Assert.IsNotNull(process);
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
        }

        var files = new LocalFiles();
        IReadOnlyList<FileEntry> entries = files.ListAsync(_directory).GetAwaiter().GetResult();
        Assert.AreEqual(FileKind.Link, entries.Single(entry => entry.Name == "link").Kind, "the junction");
        Assert.AreEqual(FileKind.Folder, entries.Single(entry => entry.Name == "target").Kind, "the folder beside it");

        Assert.IsNotNull(LocalFiles.LinkTarget(link), "a live junction's target");
        Directory.Delete(link); // removes the junction, not its target
        Assert.IsNull(LocalFiles.LinkTarget(link), "a link that is gone has no target, and no exception");
    }

    [TestMethod]
    public async Task A_deleted_file_is_in_the_recycle_bin()
    {
        string file = Path.Combine(_directory, "recycled.txt");
        File.WriteAllText(file, "bye");
        string? recycled = null;
        try
        {
            Assert.IsNull(await RecycleBin.SendAsync(file, IntPtr.Zero), "the Recycle Bin took it");
            Assert.IsFalse(File.Exists(file), "the file is gone from the folder");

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
                    for (int i = 0; i < items.Count; i++)
                    {
                        dynamic item = items.Item(i);
                        string from = (string)item.ExtendedProperty("System.Recycle.DeletedFrom");
                        // This test's own file, not any other item from that
                        // folder (vetting M-16).
                        if (string.Equals(from.TrimEnd('\\'), _directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
                            string.Equals((string)item.Name, "recycled.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            found.SetResult((string)item.Path);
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
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "the Recycle Bin lookup finished");
            recycled = await found.Task;
            Assert.IsNotNull(recycled, "the Recycle Bin has the file");
        }
        finally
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
    }
}
