using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The command line's words, wildcards and the text it may print (PLAN.md 7.1).</summary>
[TestClass]
public sealed class FileWordsTests
{
    [TestMethod]
    [DataRow("get a.txt D:\\x", "get:0:0|a.txt:4:0|D:\\x:10:0")]
    [DataRow("get \"my file\" 'b c'", "get:0:0|my file:4:1|b c:14:1")]
    [DataRow("cd \"open quote", "cd:0:0|open quote:3:1")]
    [DataRow("   ", "")]
    [DataRow("\"\"", ":0:1")]
    public void Lines_become_words(string line, string expected)
    {
        string actual = string.Join(
            "|",
            FileWords.Split(line).Select(word => $"{word.Text}:{word.Start}:{(word.Quoted ? 1 : 0)}"));
        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    [DataRow("*.log", "a.log", false, true)]
    [DataRow("*.LOG", "a.log", false, false)]
    [DataRow("*.LOG", "a.log", true, true)]
    [DataRow("a?c", "abc", false, true)]
    [DataRow("a?c", "ac", false, false)]
    [DataRow("*", ".bashrc", false, false)]
    [DataRow(".*", ".bashrc", false, true)]
    [DataRow("[1]*", "[1].txt", false, true)]
    [DataRow("[1]?", "[1].txt", false, false)]
    [DataRow("a*b", "ab", false, true)]
    public void Wildcards(string pattern, string name, bool ignoreCase, bool matches) =>
        Assert.AreEqual(matches, FileWords.Matches(pattern, name, ignoreCase), $"{pattern} against {name}");

    [TestMethod]
    public void Wildcards_are_only_in_the_last_part()
    {
        Assert.IsTrue(FileWords.HasWildcard(new FileWord("dir/*.log", false, 0)));
        Assert.IsFalse(FileWords.HasWildcard(new FileWord("*dir/file", false, 0)));
        Assert.IsFalse(FileWords.HasWildcard(new FileWord("*.log", true, 0)), "a quoted word has none");
        Assert.IsFalse(FileWords.HasWildcard(new FileWord("a[b].txt", false, 0)), "[ is ordinary");
    }

    [TestMethod]
    [DataRow("plain", "plain")]
    [DataRow("my file", "\"my file\"")]
    [DataRow("a\"b", "'a\"b'")]
    [DataRow("a'b", "\"a'b\"")]
    [DataRow("a\"b'c", null)]
    [DataRow("a\u0001b", null)]
    [DataRow("old\\", "\"old\\\"")]
    [DataRow("a;", "\"a;\"")]
    [DataRow("~", "./~")]
    public void Names_are_quoted(string name, string? expected)
    {
        string? quoted = FileWords.Quote(name);
        if (expected is null)
        {
            Assert.IsNull(quoted, name);
        }
        else
        {
            Assert.AreEqual(expected, quoted, name);
        }
    }

    /// <summary>A line that would delete, overwrite or change something else than it says.</summary>
    [TestMethod]
    public void No_folder_name_can_run_anything_in_a_shell()
    {
        Assert.AreEqual("cd \"/srv/my app; ls & 'x' #1\"", FileWords.ShellLine("/srv/my app; ls & 'x' #1"));
        Assert.AreEqual("pushd \"C:/a b\"", FileWords.ShellLine("/C:/a b"));
        foreach (char sign in "\"$`\\!%\u201C\u201D\u201E\r\n\t\u001B\u0003\u007F\u0085")
        {
            Assert.IsNull(FileWords.ShellLine($"/srv/a{sign}b"), $"U+{(int)sign:X4}");
        }
    }

    [TestMethod]
    [DataRow(@"rm -r old\ logs", true)]
    [DataRow("rm a.txt &&put b.txt", true)]
    [DataRow("rm a.txt # b.txt", true)]
    [DataRow("rm key's", true)]
    [DataRow("rm old.log> new.log", true)]
    [DataRow("rename my file.txt new.txt", true)]
    [DataRow("rm \"a;b\" '&&' \"#\"", false)]
    [DataRow("rm a b c d", false)]
    public void Lines_that_say_something_else_are_refused(string line, bool refused) =>
        Assert.AreEqual(refused, FileCommands.Refusal(line, FileWords.Split(line)) is not null, line);

    [TestMethod]
    public void Control_characters_are_shown()
    {
        Assert.AreEqual("a\\x1B[2Jb", FileWords.Visible("a\u001b[2Jb"));
        Assert.AreEqual("a\\x0Ab", FileWords.Visible("a\nb"));
        Assert.AreEqual("a\\u202Eb", FileWords.Visible("a\u202eb"));
        Assert.AreEqual("å", FileWords.Visible("å"));
        Assert.AreEqual("\\x7F", FileWords.Visible("\u007f"));
        Assert.AreEqual("\\x85", FileWords.Visible("\u0085"));
    }
}
