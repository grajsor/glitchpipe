using System.Diagnostics;
using System.IO;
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
    }
}
