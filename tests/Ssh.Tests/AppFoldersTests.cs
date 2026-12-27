using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The settings' folder (PLAN.md 4.7), with made-up folders only.</summary>
[TestClass]
public sealed class AppFoldersTests
{
    private string _top = string.Empty;
    private string? _settings;
    private string? _sessions;

    [TestInitialize]
    public void Begin()
    {
        _top = Path.Combine(Path.GetTempPath(), "gp-folders-" + Guid.NewGuid().ToString("N"));
        _settings = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        _sessions = Environment.GetEnvironmentVariable("SSH_SESSIONS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", null);
        Environment.SetEnvironmentVariable("SSH_SESSIONS", null);
    }

    [TestCleanup]
    public void End()
    {
        SettingsMove.AtStep = null;
        AppFolders.ResetForTests();
        Environment.SetEnvironmentVariable("SSH_SETTINGS", _settings);
        Environment.SetEnvironmentVariable("SSH_SESSIONS", _sessions);
        if (Directory.Exists(_top))
        {
            Directory.Delete(_top, recursive: true);
        }
    }

    private AppRoots Pc(string name)
    {
        string pc = Path.Combine(_top, name);
        foreach (string folder in new[] { "exe", "Roaming", "Local" })
        {
            Directory.CreateDirectory(Path.Combine(pc, folder));
        }

        return new AppRoots(
            Path.Combine(pc, "exe"),
            Path.Combine(pc, "Roaming", "GlitchPipe"),
            Path.Combine(pc, "Local", "GlitchPipe"),
            Path.Combine(pc, "Roaming", "ssh"),
            Path.Combine(pc, "Local", "ssh"));
    }

    private static void Put(string folder, string whose)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "settings.json"), $$"""{ "terminalFontSize": 12, "whose": "{{whose}}" }""");
        File.WriteAllText(Path.Combine(folder, "sessions.json"), $$"""{ "version": 5, "folders": [], "sessions": [ { "name": "{{whose}}", "host": "h.lan", "user": "u" } ] }""");
        File.WriteAllText(Path.Combine(folder, "rdp_known_hosts"), whose + "\n");
    }

    /// <summary>All three files are in the folder, and all are the same set's.</summary>
    private static void Has(string folder, string whose, string when)
    {
        foreach (string name in new[] { "settings.json", "sessions.json", "rdp_known_hosts" })
        {
            string path = Path.Combine(folder, name);
            Assert.IsTrue(File.Exists(path), $"{when}: {name} is not in {folder}");
            StringAssert.Contains(File.ReadAllText(path), whose, $"{when}: {name}");
        }
    }

    [TestMethod]
    public void A_switch_of_the_settings_folder_loses_nothing()
    {
        // There and back with nothing in the way; the next start finds them there.
        AppRoots roots = Pc("plain");
        Put(roots.OldRoaming, "mine"); // as 261227.1 left them
        AppFolders.Choose(roots);
        Assert.AreEqual(roots.Roaming, AppFolders.Settings, "an older version's folder is taken over");
        Has(roots.OldRoaming, "mine", "through the link, for an older version");
        foreach (SettingsPlace to in new[] { SettingsPlace.BesideExe, SettingsPlace.Roaming })
        {
            Assert.IsNull(AppFolders.MoveTo(to, KeepSettings.Mine), $"to {to}");
            Has(AppFolders.Settings, "mine", $"to {to}");
            string left = to == SettingsPlace.BesideExe ? roots.Roaming : roots.Beside!;
            Assert.IsFalse(File.Exists(Path.Combine(left, "sessions.json")), $"to {to}: never in both");
            AppFolders.Choose(roots);
            Assert.AreEqual(to, AppFolders.Place, "the next start");
        }

        // Settings in both places: the ones that give way are kept.
        foreach (KeepSettings keep in new[] { KeepSettings.Mine, KeepSettings.Others })
        {
            roots = Pc("both" + keep);
            Put(roots.Beside!, "mine");
            Put(roots.Roaming, "others");
            AppFolders.Choose(roots);
            Assert.IsNotNull(AppFolders.FoundIn(SettingsPlace.Roaming), "there is something to ask about");
            Assert.IsNull(AppFolders.MoveTo(SettingsPlace.Roaming, keep));
            Has(roots.Roaming, keep == KeepSettings.Mine ? "mine" : "others", $"keep {keep}");
            string beside = Path.GetDirectoryName(keep == KeepSettings.Mine ? roots.Roaming : roots.Beside)!;
            Has(Directory.GetDirectories(beside, "GlitchPipe before *").Single(), keep == KeepSettings.Mine ? "others" : "mine", $"put aside, keep {keep}");
        }

        // A failure at each step: all as it was, or all there. Never a part, never none.
        List<string> steps = [];
        int refused = 0;
        for (int fail = -1; fail < steps.Count; fail++)
        {
            roots = Pc($"step{fail}");
            Put(roots.Beside!, "mine");
            Put(roots.Roaming, "others");
            AppFolders.Choose(roots);
            int step = -1;
            SettingsMove.AtStep = name =>
            {
                step++;
                if (fail < 0)
                {
                    steps.Add(name);
                }
                else if (step == fail)
                {
                    throw new IOException("the disk is full");
                }
            };
            string? why = AppFolders.MoveTo(SettingsPlace.Roaming, KeepSettings.Mine);
            SettingsMove.AtStep = null;
            string when = fail < 0 ? "no failure" : $"failure at {steps[fail]}";
            refused += why is null ? 0 : 1;
            Assert.AreEqual(why is null ? roots.Roaming : roots.Beside, AppFolders.Settings, when);
            Has(AppFolders.Settings, "mine", when);
            AppFolders.Choose(roots);
            Has(AppFolders.Settings, "mine", when + ", the next start");
            string others = why is null ? Directory.GetDirectories(Path.GetDirectoryName(roots.Roaming)!, "GlitchPipe before *").Single() : roots.Roaming;
            Has(others, "others", when);
        }

        Assert.IsTrue(refused > 5 && refused < steps.Count, $"both ends are seen: {refused} of {steps.Count}");

        // A place that cannot be read now is not an empty one.
        roots = Pc("away");
        string drive = Path.Combine(_top, "drive");
        Put(drive, "mine");
        OldFolders.MakeLink(roots.Roaming, drive);
        Directory.Move(drive, drive + " away");
        AppFolders.Choose(roots);
        Assert.AreEqual(roots.Roaming, AppFolders.Settings, "away: no new set anywhere else");
        Assert.IsFalse(File.Exists(Path.Combine(roots.Beside!, "sessions.json")) || File.Exists(Path.Combine(roots.Beside!, "settings.json")));
        Directory.Move(drive + " away", drive);
        AppFolders.Choose(roots);
        Has(AppFolders.Settings, "mine", "back again");

        // One setting saved beside the exe by a copy that did not see the move does not hide the sessions.
        roots = Pc("stray");
        Put(roots.Roaming, "mine");
        Directory.CreateDirectory(roots.Beside!);
        File.WriteAllText(Path.Combine(roots.Beside!, "settings.json"), "{}");
        AppFolders.Choose(roots);
        Has(AppFolders.Settings, "mine", "a stray settings.json beside the exe");
    }
}
