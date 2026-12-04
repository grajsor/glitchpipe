using System.Text;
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

        var shown = new List<string>();
        var longEditor = new LineEditor(shown.Add) { Columns = 20 };
        string typed = new([.. Enumerable.Range(0x21, 60).Select(code => (char)code)]);
        longEditor.Feed(typed);
        longEditor.Feed("\r");
        Assert.IsTrue(shown.Any(text => text.Contains(typed, StringComparison.Ordinal)), "the whole line is shown once, in one text");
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
    public void The_command_stays_above_its_output()
    {
        (LineEditor editor, Screen screen) = MakeScreen();
        editor.Feed("ls");
        editor.Feed("\r");
        editor.Busy = true;
        editor.Print("a\nb");
        editor.Busy = false;
        Assert.AreEqual("> ls|a|b|> ", string.Join("|", screen.Rows));
    }

    [TestMethod]
    public void A_result_keeps_the_line_being_typed()
    {
        (LineEditor editor, Screen screen) = MakeScreen();
        editor.Feed("pu");
        editor.Print("done");
        Assert.AreEqual("done|> pu", string.Join("|", screen.Rows));
    }

    [TestMethod]
    public void Ctrl_C_reaches_a_running_command()
    {
        (LineEditor editor, _) = MakeScreen();
        string? entered = null;
        int interrupted = 0;
        editor.Entered += line =>
        {
            entered = line;
            editor.Busy = true;
        };
        editor.Interrupted += _ => interrupted++;
        editor.Busy = true;
        editor.Feed("ls\r");
        editor.Feed("\u0003");
        Assert.AreEqual(1, interrupted, "Ctrl+C is raised at once");
        editor.Busy = false;
        Assert.IsNull(entered, "ls does not run afterwards");
    }

    [TestMethod]
    public void Two_commands_typed_ahead_both_run()
    {
        (LineEditor editor, _) = MakeScreen();
        var entered = new List<string>();
        editor.Entered += line =>
        {
            entered.Add(line);
            editor.Busy = true;
        };
        editor.Busy = true;
        editor.Feed("ls\rpwd\r");
        Assert.AreEqual(0, entered.Count, "nothing runs while busy");
        editor.Busy = false;
        Assert.AreEqual("ls", string.Join("|", entered), "the first runs, the second waits");
        editor.Busy = false;
        Assert.AreEqual("ls|pwd", string.Join("|", entered), "the second runs when the first ends");
    }

    [TestMethod]
    public void Nothing_printed_is_obeyed()
    {
        (LineEditor editor, Screen screen) = MakeScreen();
        editor.Print("a\u001b]52;c;QQ==\u0007b");
        string shown = string.Join("\n", screen.Rows);
        Assert.IsFalse(shown.Contains('\u001b'), "no raw escape reaches the terminal");
        StringAssert.Contains(shown, "a\\x1B]52;c;QQ==\\x07b");

        editor.Prompt = "x\u001b[2Jy";
        StringAssert.Contains(string.Join("\n", screen.Rows), "x\\x1B[2Jy");
    }

    [TestMethod]
    public void Keys_it_does_not_know_do_nothing()
    {
        (LineEditor editor, _) = MakeScreen();
        editor.Feed("ab");
        editor.Feed("\u001bOP");
        editor.Feed("\u001bx");
        editor.Feed("\u001b[1;5D");
        editor.Feed("\u001b[15~");
        Assert.AreEqual("ab", editor.Line);
    }

    private static (LineEditor Editor, Screen Screen) MakeScreen(string prompt = "> ")
    {
        var screen = new Screen();
        var editor = new LineEditor(screen.Feed) { Prompt = prompt };
        return (editor, screen);
    }

    /// <summary>The few terminal sequences the editor draws with, on rows of text.</summary>
    private sealed class Screen
    {
        private readonly List<StringBuilder> _rows = [new()];
        private int _row;
        private int _column;

        public IReadOnlyList<string> Rows => [.. _rows.Select(row => row.ToString())];

        public void Feed(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char character = text[i];
                if (character == '\u001b')
                {
                    i = Escape(text, i);
                    continue;
                }

                if (character == '\r')
                {
                    _column = 0;
                    continue;
                }

                if (character == '\n')
                {
                    _row++;
                    if (_row == _rows.Count)
                    {
                        _rows.Add(new StringBuilder());
                    }

                    _column = 0;
                    continue;
                }

                if (character == '\b')
                {
                    _column = Math.Max(0, _column - 1);
                    continue;
                }

                if (character < ' ')
                {
                    continue;
                }

                StringBuilder row = _rows[_row];
                while (row.Length < _column)
                {
                    row.Append(' ');
                }

                if (_column < row.Length)
                {
                    row[_column] = character;
                }
                else
                {
                    row.Append(character);
                }

                _column++;
            }
        }

        private int Escape(string text, int i)
        {
            int j = i + 1;
            if (j >= text.Length)
            {
                return j - 1;
            }

            char kind = text[j];
            if (kind == '[')
            {
                int end = j + 1;
                while (end < text.Length && text[end] >= 0x20 && text[end] <= 0x3F)
                {
                    end++;
                }

                while (end < text.Length && text[end] >= 0x20 && text[end] <= 0x2F)
                {
                    end++;
                }

                if (end >= text.Length)
                {
                    return text.Length - 1;
                }

                char final = text[end];
                string body = text[(j + 1)..end];
                if (final == 'K')
                {
                    _rows[_row].Length = Math.Min(_rows[_row].Length, _column);
                }
                else if (final == 'J' && body == "2")
                {
                    _rows.Clear();
                    _rows.Add(new StringBuilder());
                    _row = 0;
                    _column = 0;
                }
                else if (final == 'H')
                {
                    _row = 0;
                    _column = 0;
                }

                return end;
            }

            if (kind == ']')
            {
                int end = j + 1;
                while (end < text.Length)
                {
                    if (text[end] == '\a')
                    {
                        end++;
                        break;
                    }

                    if (text[end] == '\u001b' && end + 1 < text.Length && text[end + 1] == '\\')
                    {
                        end += 2;
                        break;
                    }

                    end++;
                }

                return end - 1;
            }

            return kind == 'O' ? Math.Min(text.Length - 1, j + 1) : j;
        }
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
        editor.Paste("\u0001");
        Assert.AreEqual("xa b", editor.Line, "a pasted control character is dropped");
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
