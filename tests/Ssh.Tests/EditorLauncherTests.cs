using System.IO;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class EditorLauncherTests
{
    [TestMethod]
    public void A_runnable_type_is_edited_never_run()
    {
        static bool Runs(string extension) => extension is ".bat" or ".exe";
        static bool Edits(string path) => path.EndsWith(".bat", StringComparison.Ordinal);

        Assert.AreEqual(EditorAction.Default, EditorLauncher.ActionFor(@"C:\x\notes.txt", Runs, Edits), "a text file opens as Windows has it");
        Assert.AreEqual(EditorAction.Notepad, EditorLauncher.ActionFor(@"C:\x\Makefile", Runs, Edits), "no extension: never given to Windows to open");
        Assert.AreEqual(EditorAction.Notepad, EditorLauncher.ActionFor(@"C:\x\release 1.2 notes", Runs, Edits), "a space in it: no extension for Windows");
        Assert.AreEqual(EditorAction.Edit, EditorLauncher.ActionFor(@"C:\x\run.bat", Runs, Edits), "a script with an edit action is edited");
        Assert.AreEqual(EditorAction.Notepad, EditorLauncher.ActionFor(@"C:\x\setup.exe", Runs, Edits), "a program with no edit action goes to Notepad");

        // This PC's own answer: what Windows runs, by PATHEXT and its own list.
        foreach (string runs in new[] { ".bat", ".cmd", ".exe", ".js", ".vbs", ".lnk", ".msi", ".BAT", ".sh", ".py", ".jar", ".pyc", ".pyo", ".wlua", ".phar", ".a3x", ".rdp", ".searchconnector-ms", ".diagcab", ".msix" })
        {
            Assert.IsTrue(EditorLauncher.Runs(runs), $"{runs} would run");
            Assert.AreNotEqual(EditorAction.Default, EditorLauncher.ActionFor(@"C:\x\file" + runs), $"{runs} is never opened");
        }

        foreach (string text in new[] { ".txt", ".log", ".conf", ".json" })
        {
            Assert.IsFalse(EditorLauncher.Runs(text), $"{text} does not run");
        }
    }

    [TestMethod]
    public void A_viewer_is_started_with_the_file_as_its_argument()
    {
        Assert.AreEqual("\"C:\\a&b.txt\"", EditorLauncher.ViewerStart(@"C:\v.cmd", @"C:\a&b.txt").Arguments, "quoted: cmd.exe never reads a server's & as a command");
        Assert.ThrowsExactly<InvalidOperationException>(() => EditorLauncher.ViewerStart(@"C:\v.cmd", @"C:\%PATH%.txt"), "nor expands a server's %");

        string seam = Path.Combine(Path.GetTempPath(), "ssh-view-seam-" + Guid.NewGuid().ToString("N") + ".txt");
        string? previous = Environment.GetEnvironmentVariable(EditorLauncher.SeamVariable);
        try
        {
            Environment.SetEnvironmentVariable(EditorLauncher.SeamVariable, seam);
            EditorLauncher.OpenViewer(@"C:\v.exe", @"C:\a b.txt");
            Assert.AreEqual("C:\\v.exe\tC:\\a b.txt\n", File.ReadAllText(seam), "one line, program and path");
        }
        finally
        {
            Environment.SetEnvironmentVariable(EditorLauncher.SeamVariable, previous);
            if (File.Exists(seam))
            {
                File.Delete(seam);
            }
        }
    }
}
