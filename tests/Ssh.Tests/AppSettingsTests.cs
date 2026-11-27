using System.IO;
using System.Windows.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class AppSettingsTests
{
    [TestMethod]
    public void Settings_round_trip_and_a_bad_file_means_the_defaults()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        string? before = Environment.GetEnvironmentVariable("SSH_SETTINGS");
        Environment.SetEnvironmentVariable("SSH_SETTINGS", path);
        try
        {
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "no file: the defaults");
            Assert.AreEqual("Cascadia Mono", AppSettings.Current.TerminalFont);
            Assert.AreEqual(10, AppSettings.Current.TerminalFontSize);

            var chosen = new AppSettings { InterfaceFont = "Consolas", TerminalFont = "Consolas", TerminalFontSize = 14 };
            AppSettings.Save(chosen);
            Assert.AreEqual(chosen, AppSettings.Load());
            StringAssert.Contains(File.ReadAllText(path), "\"terminalFontSize\": 14");

            File.WriteAllText(path, """{ "terminalFont": "Consolas", "terminalFontSize": 99 }""");
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "an out-of-range size: the defaults");
            File.WriteAllText(path, "not json");
            Assert.AreEqual(new AppSettings(), AppSettings.Load(), "unreadable: the defaults");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_SETTINGS", before);
            File.Delete(path);
            _ = AppSettings.Load();
        }
    }

    [TestMethod]
    public void Recent_path_defaults_to_appdata_and_ssh_recent_moves_it()
    {
        string? before = Environment.GetEnvironmentVariable("SSH_RECENT");
        try
        {
            Environment.SetEnvironmentVariable("SSH_RECENT", null);
            Assert.AreEqual(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ssh", "recent.json"),
                AppSettings.RecentPath);

            string moved = Path.Combine(Path.GetTempPath(), "ssh-recent-" + Guid.NewGuid().ToString("N") + ".json");
            Environment.SetEnvironmentVariable("SSH_RECENT", moved);
            Assert.AreEqual(moved, AppSettings.RecentPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_RECENT", before);
        }
    }

    [TestMethod]
    public void Font_rules_are_enforced()
    {
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings(), out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 5 }, out _));
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 6 }, out _));
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 36 }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TerminalFontSize = 37 }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { TerminalFont = "" }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { InterfaceFont = "A, B" }, out _), "one family, no list");
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { InterfaceFont = "bad\nfont" }, out _));
        Assert.AreEqual(30, new AppSettings().KeepAliveSeconds, "the keepalive the app always had");
        Assert.IsFalse(new AppSettings().Compression, "compression is opt-in");
        Assert.IsTrue(AppSettings.TryValidate(new AppSettings { KeepAliveSeconds = 0 }, out _));
        Assert.IsFalse(AppSettings.TryValidate(new AppSettings { KeepAliveSeconds = 3601 }, out _));
    }

    [TestMethod]
    public void Copy_and_paste_defaults_are_securecrt_like_and_checked()
    {
        var defaults = new AppSettings();
        Assert.IsFalse(defaults.RightClickPastes, "Shift+right-click pastes; a plain one does not");
        Assert.IsTrue(defaults.EditMultiLinePaste, "a multi-line paste is shown first");
        Assert.IsFalse(defaults.WordDelimiters.Any(char.IsLetterOrDigit), "letters and digits make words");
        Assert.IsFalse(defaults.WordDelimiters.Contains('_', StringComparison.Ordinal), "so does _");
        Assert.IsTrue(AppSettings.TryValidate(defaults with { WordDelimiters = "" }, out _), "none at all: words end at whitespace");
        Assert.IsFalse(AppSettings.TryValidate(defaults with { WordDelimiters = "a\tb" }, out _), "no control characters");
        Assert.IsFalse(AppSettings.TryValidate(defaults with { WordDelimiters = new string('.', 101) }, out _));
    }

    [TestMethod]
    public void Only_monospace_families_are_offered()
    {
        Assert.IsTrue(MonospaceFonts.IsMonospace(new FontFamily("Consolas")));
        Assert.IsTrue(MonospaceFonts.IsMonospace(new FontFamily("Courier New")));
        Assert.IsFalse(MonospaceFonts.IsMonospace(new FontFamily("Arial")));
        Assert.IsFalse(MonospaceFonts.IsMonospace(new FontFamily("Segoe UI")));
        CollectionAssert.Contains(MonospaceFonts.All.ToArray(), "Consolas");
        CollectionAssert.DoesNotContain(MonospaceFonts.All.ToArray(), "Arial");
    }
}
