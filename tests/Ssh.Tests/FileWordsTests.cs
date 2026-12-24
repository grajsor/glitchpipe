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
    [DataRow(">b", "\">b\"")]
    [DataRow("a&b", "a&b")]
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

    /// <summary>A line that would delete, overwrite or change something else than it says; null: it runs.</summary>
    [TestMethod]
    [DataRow(@"rm -r old\ logs", "quote a name with a blank: \"old logs\"")]
    [DataRow(@"cd a\ b\ c", "quote a name with a blank: \"a b c\"")]
    [DataRow(@"get -r my\ dir C:\x", "quote a name with a blank: \"my dir\"")]
    [DataRow(@"put C:\my\ up\ x", "quote a name with a blank: \"up x\"")]
    [DataRow(@"mput a.txt my\ file.txt", "quote a name with a blank: \"my file.txt\"")]
    [DataRow("rm a.txt &&put b.txt", "one command a line · quote a name with &&")]
    [DataRow("rm a.txt||ls", "one command a line · quote a name with ||")]
    [DataRow("rm \"my dir\";ls", "one command a line · quote a name with ;")]
    [DataRow("ls |grep a", "one command a line · quote a name with |")]
    [DataRow("ls >>copy", "one command a line · quote a name with >>")]
    [DataRow("rm a.txt # b.txt", "one command a line · quote a name with #")]
    [DataRow("rm key's", "quote a name with a ': \"key's\"")]
    [DataRow("chmod 600 key.pem\"", "quote a name with a \": 'key.pem\"'")]
    [DataRow("get -r a b c", "get: one name and where to put it · mget copies several")]
    [DataRow(@"lcd C:\Program Files", "lcd: one folder · quote a name with a blank")]
    [DataRow("rename my file.txt new.txt", "rename: two names · quote a name with a blank")]
    [DataRow("ln -s a b c", "ln: -s <target> <name> · quote a name with a blank")]
    [DataRow("chmod 600 key.pem \"", "\"\": nothing matches")]
    [DataRow("cd ''", "\"\": nothing matches")]
    [DataRow("get a.txt \" \"", "\" \": nothing matches")]
    [DataRow(@"put C:\my\ x", null)]
    [DataRow(@"put my\ x -r", null)]
    [DataRow(@"lls my\ ", null)]
    [DataRow(@"get -r a C:\x\ ", null)]
    [DataRow("rm \"a;b\" '&&' \"#\" \"old\\\" c", null)]
    [DataRow(@"rm a\b a&b a>b c#", null)]
    [DataRow("rm \" \"", null)]
    [DataRow("cd \"my dir", null)]
    [DataRow("ls -la *.log", null)]
    [DataRow("cd", null)]
    [DataRow("rm a b c d", null)]
    public void Lines_that_say_something_else_are_refused(string line, string? refusal) =>
        Assert.AreEqual(refusal, FileCommands.Refusal(line, FileWords.Split(line)), line);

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
