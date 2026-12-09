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
        Assert.AreEqual(EditorAction.Default, EditorLauncher.ActionFor(@"C:\x\Makefile", Runs, Edits), "no extension: nothing to run");
        Assert.AreEqual(EditorAction.Edit, EditorLauncher.ActionFor(@"C:\x\run.bat", Runs, Edits), "a script with an edit action is edited");
        Assert.AreEqual(EditorAction.Notepad, EditorLauncher.ActionFor(@"C:\x\setup.exe", Runs, Edits), "a program with no edit action goes to Notepad");

        // This PC's own answer: what Windows runs, by PATHEXT and its own list.
        foreach (string runs in new[] { ".bat", ".cmd", ".exe", ".js", ".vbs", ".lnk", ".msi", ".BAT" })
        {
            Assert.IsTrue(EditorLauncher.Runs(runs), $"{runs} would run");
            Assert.AreNotEqual(EditorAction.Default, EditorLauncher.ActionFor(@"C:\x\file" + runs), $"{runs} is never opened");
        }

        foreach (string text in new[] { ".txt", ".log", ".conf", ".json", ".sh" })
        {
            Assert.IsFalse(EditorLauncher.Runs(text), $"{text} does not run");
        }
    }
}
