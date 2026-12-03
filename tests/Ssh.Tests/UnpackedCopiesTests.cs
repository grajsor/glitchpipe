using System.IO;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class UnpackedCopiesTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private string _root = string.Empty;

    [TestInitialize]
    public void Create() => _root = Directory.CreateTempSubdirectory("ssh-unpacked-").FullName;

    [TestCleanup]
    public void Delete() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void Old_copies_go_and_the_own_and_recent_ones_stay()
    {
        string own = Copy(".net", "own", days: 9);
        string old = Copy(".net", "old", days: 2);
        string recent = Copy(".net", "recent", days: 0.5);

        Assert.AreEqual(1, UnpackedCopies.Clean(own + Path.DirectorySeparatorChar, Now));

        Assert.IsTrue(Directory.Exists(own), "the running copy");
        Assert.IsTrue(Directory.Exists(recent), "a copy started in the last day");
        Assert.IsFalse(Directory.Exists(old), "an old copy");
        Assert.AreEqual(2, Directory.GetDirectories(Path.GetDirectoryName(own)!).Length, "nothing half-deleted is left");
        Assert.AreEqual(Now, Directory.GetLastWriteTimeUtc(own), "the running copy is marked as used");
    }

    [TestMethod]
    public void A_copy_another_running_app_has_loaded_stays_whole()
    {
        string own = Copy(".net", "own", days: 0);
        string running = Copy(".net", "running", days: 5);
        string library = Path.Combine(running, "version.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), library);
        Directory.SetLastWriteTimeUtc(running, Now.AddDays(-5));
        nint loaded = NativeLibrary.Load(library);
        try
        {
            Assert.AreEqual(0, UnpackedCopies.Clean(own, Now));
            Assert.AreEqual(2, Directory.GetFiles(running).Length, "every file is still there");
        }
        finally
        {
            NativeLibrary.Free(loaded);
        }
    }

    [TestMethod]
    public void A_plain_build_folders_neighbours_are_left_alone()
    {
        string own = Copy("bin", "own", days: 0);
        string neighbour = Copy("bin", "neighbour", days: 30);

        Assert.AreEqual(0, UnpackedCopies.Clean(own, Now));
        Assert.IsTrue(Directory.Exists(neighbour));
    }

    private string Copy(string layout, string name, double days)
    {
        string path = Path.Combine(_root, layout, "Ssh.App", name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "app.dll"), name);
        Directory.SetLastWriteTimeUtc(path, Now.AddDays(-days));
        return path;
    }
}
