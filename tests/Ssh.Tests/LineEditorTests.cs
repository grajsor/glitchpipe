using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>The command line's editor (PLAN.md 7.1): one thread, one row, history and keys.</summary>
[TestClass]
public sealed partial class LineEditorTests
{
    [GeneratedRegex("\\x1b\\[[0-9;?]*[A-Za-z~]")]
    private static partial Regex Ansi();

    private static (LineEditor Editor, List<string> Shown) Make()
    {
        var shown = new List<string>();
        var editor = new LineEditor(shown.Add) { Prompt = "> " };
        return (editor, shown);
    }

    [TestMethod]
    public void Typing_and_moving()
    {
        (LineEditor editor, _) = Make();
        editor.Feed("abc");
        Assert.AreEqual("abc", editor.Line);
        Assert.AreEqual(3, editor.Cursor);

        editor.Feed("\u001b[D");
        Assert.AreEqual(2, editor.Cursor, "Left");
        editor.Feed("X");
        Assert.AreEqual("abXc", editor.Line);
        Assert.AreEqual(3, editor.Cursor);
        editor.Feed("\u001b[H");
        Assert.AreEqual(0, editor.Cursor, "Home");
        editor.Feed("\u001b[D");
        Assert.AreEqual(0, editor.Cursor, "Left at the start stays");
        editor.Feed("\u001b[F");
        Assert.AreEqual(4, editor.Cursor, "End");
        editor.Feed("\u001b[C");
        Assert.AreEqual(4, editor.Cursor, "Right at the end stays");
        editor.Feed("\u001b[Z");
        Assert.AreEqual(4, editor.Cursor, "an unknown sequence is ignored");
    }

    [TestMethod]
    public void History()
    {
        (LineEditor editor, _) = Make();
        editor.Feed("one\r");
        editor.Feed("two\r");
        editor.Feed("thr");
        editor.Feed("\u001b[A");
        Assert.AreEqual("two", editor.Line, "Up goes back");
        editor.Feed("\u001b[A");
        Assert.AreEqual("one", editor.Line);
        editor.Feed("\u001b[B");
        Assert.AreEqual("two", editor.Line, "Down comes forward");
        editor.Feed("\u001b[B");
        Assert.AreEqual("thr", editor.Line, "the line being typed comes back at the bottom");

        editor.Feed("\r");
        editor.Feed("thr\r");
        editor.Feed("\u001b[A");
        Assert.AreEqual("thr", editor.Line, "a repeat in a row is not kept");
        editor.Feed("\u001b[A");
        Assert.AreEqual("two", editor.Line);
    }

    [TestMethod]
    public void Deleting()
    {
        (LineEditor editor, _) = Make();
        editor.Feed("abcd");
        editor.Feed("\u001b[D");
        Assert.AreEqual(3, editor.Cursor, "Left before Delete");
        editor.Feed("\u001b[3~");
        Assert.AreEqual("abc", editor.Line, "Delete");
        Assert.AreEqual(3, editor.Cursor);
        editor.Feed("\u007f");
        Assert.AreEqual("ab", editor.Line, "Backspace");
        Assert.AreEqual(2, editor.Cursor);

        editor.Feed("\u0015");
        Assert.AreEqual(string.Empty, editor.Line, "Ctrl+U clears before the cursor");

        editor.Feed("one two");
        editor.Feed("\u0017");
        Assert.AreEqual("one ", editor.Line, "Ctrl+W deletes a word");
        editor.Feed("\u0001");
        Assert.AreEqual(0, editor.Cursor, "Ctrl+A");
        editor.Feed("\u000b");
        Assert.AreEqual(string.Empty, editor.Line, "Ctrl+K clears after the cursor");
    }

    [TestMethod]
    public void A_paste_never_runs()
    {
        (LineEditor editor, _) = Make();
        string? entered = null;
        editor.Entered += line => entered = line;
        editor.Feed("x");
        editor.Paste("a\r\nb");
        Assert.AreEqual("xa b", editor.Line);
        Assert.IsNull(entered, "a pasted line break never enters");
    }

    [TestMethod]
    public void Keys_wait_while_busy()
    {
        (LineEditor editor, _) = Make();
        string? entered = null;
        editor.Entered += line => entered = line;
        editor.Busy = true;
        editor.Feed("ls\r");
        Assert.AreEqual(string.Empty, editor.Line);
        Assert.IsNull(entered, "nothing runs while busy");
        editor.Busy = false;
        Assert.AreEqual("ls", entered, "the kept keys run when it ends");
        Assert.AreEqual(string.Empty, editor.Line);
    }

    [TestMethod]
    public void A_long_line_stays_on_one_row()
    {
        (LineEditor editor, List<string> shown) = Make();
        editor.Prompt = string.Empty;
        editor.Columns = 80;
        editor.Feed(new string('a', 199) + "b");
        Assert.IsTrue(shown.Count > 0, "the line was drawn");
        string drawing = Ansi().Replace(shown[^1], string.Empty);
        string row = drawing.Split('\r')[1];
        Assert.IsTrue(row.Length <= 80, $"the row is {row.Length} characters: {row}");
        StringAssert.Contains(row, "b", "the last letter typed is visible");
    }
}
