using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class ViewerTextTests
{
    [TestMethod]
    public void Code_page_437_has_a_character_for_every_byte()
    {
        for (int value = 0; value <= 0xFF; value++)
        {
            string decoded = ViewerText.Decode([(byte)value], ViewerEncoding.Cp437);
            Assert.AreEqual(1, decoded.Length, $"0x{value:X2} is one character");
            Assert.AreNotEqual('\uFFFD', decoded[0], $"0x{value:X2} is not a replacement character");
        }

        Assert.AreEqual('A', ViewerText.Decode([0x41], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('█', ViewerText.Decode([0xDB], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('░', ViewerText.Decode([0xB0], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('▒', ViewerText.Decode([0xB1], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('▓', ViewerText.Decode([0xB2], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('─', ViewerText.Decode([0xC4], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('│', ViewerText.Decode([0xB3], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('═', ViewerText.Decode([0xCD], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('║', ViewerText.Decode([0xBA], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('╔', ViewerText.Decode([0xC9], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('╝', ViewerText.Decode([0xBC], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('▀', ViewerText.Decode([0xDF], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('▄', ViewerText.Decode([0xDC], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('☺', ViewerText.Decode([0x01], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('ä', ViewerText.Decode([0x84], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('å', ViewerText.Decode([0x86], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('ö', ViewerText.Decode([0x94], ViewerEncoding.Cp437)[0]);
        Assert.AreEqual('\u00A0', ViewerText.Decode([0xFF], ViewerEncoding.Cp437)[0]);
    }

    [TestMethod]
    public void The_encoding_is_read_from_the_first_bytes()
    {
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Detect([0xEF, 0xBB, 0xBF, 0x41], "a.txt"));
        Assert.AreEqual(ViewerEncoding.Utf16Le, ViewerText.Detect([0xFF, 0xFE, 0x41, 0x00], "a.txt"));
        Assert.AreEqual(ViewerEncoding.Utf16Be, ViewerText.Detect([0xFE, 0xFF, 0x00, 0x41], "a.txt"));
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Detect(Encoding.UTF8.GetBytes("åäö"), "a.txt"));
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Detect("plain"u8, "a.nfo"));
        Assert.AreEqual(ViewerEncoding.Cp437, ViewerText.Detect([0xDB, 0xDB, 0xB0], "RELEASE.NFO"));
        Assert.AreEqual(ViewerEncoding.Cp437, ViewerText.Detect([0xDB, 0xDB, 0xB0], "file_id.diz"));
        Assert.AreEqual(ViewerEncoding.Windows1252, ViewerText.Detect([0xE5, 0xE4, 0xF6], "a.txt"));
        byte[] cut = [.. Encoding.UTF8.GetBytes("åäö")[..^1]];
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Detect(cut, "a.txt"));

        Assert.IsFalse(ViewerText.WrapByDefault("x.NFO"));
        Assert.IsFalse(ViewerText.WrapByDefault("file_id.diz"));
        Assert.IsTrue(ViewerText.WrapByDefault("a.txt"));
        Assert.AreEqual(ViewerEncoding.Cp437, ViewerText.Next(ViewerEncoding.Utf8));
        Assert.AreEqual(ViewerEncoding.Windows1252, ViewerText.Next(ViewerEncoding.Cp437));
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Next(ViewerEncoding.Windows1252));
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Next(ViewerEncoding.Utf16Le));
        Assert.AreEqual(ViewerEncoding.Utf8, ViewerText.Next(ViewerEncoding.Utf16Be));
        Assert.AreEqual("A", ViewerText.Decode([0xEF, 0xBB, 0xBF, 0x41], ViewerEncoding.Utf8));

        string size = FileText.Size(12_400);
        Assert.AreEqual($"a.nfo · {size} · 37 % · cp437 · wrap off", ViewerText.Status("a.nfo", 12_400, 4_588, ViewerEncoding.Cp437, false));
        StringAssert.Contains(ViewerText.Status("a", 100, 0, ViewerEncoding.Utf8, false), " · 0 % · ");
        StringAssert.Contains(ViewerText.Status("a", 100, 100, ViewerEncoding.Utf8, false), " · 100 % · ");
        StringAssert.Contains(ViewerText.Status("a", 0, 0, ViewerEncoding.Utf8, false), " · 100 % · ");
        StringAssert.EndsWith(ViewerText.Status("a", 100, 50, ViewerEncoding.Utf8, true), "wrap on");
    }

    [TestMethod]
    public void Lines_break_and_wrap_at_an_offset()
    {
        byte[] breaks = "ab\r\ncd\nef\rgh"u8.ToArray();
        IReadOnlyList<ViewerLine> lines = ViewerText.Lines(breaks, 100, ViewerEncoding.Utf8, 0, atEnd: true);
        Assert.AreEqual("ab|cd|ef|gh", string.Join('|', lines.Select(line => line.Text)), "the four lines");
        Assert.AreEqual("100|104|107|110", string.Join('|', lines.Select(line => line.Offset)), "their offsets");
        Assert.AreEqual("4|3|3|2", string.Join('|', lines.Select(line => line.Bytes)), "their bytes");
        Assert.AreEqual(3, ViewerText.Lines(breaks, 100, ViewerEncoding.Utf8, 0, atEnd: false).Count, "an unfinished line is not shown");

        ViewerLine tab = ViewerText.Lines("a\tb"u8, 0, ViewerEncoding.Utf8, 0, atEnd: true).Single();
        Assert.AreEqual("a" + new string(' ', 7) + "b", tab.Text);

        IReadOnlyList<ViewerLine> wrapped = ViewerText.Lines("abcdefghij\n"u8, 100, ViewerEncoding.Utf8, 4, atEnd: true);
        Assert.AreEqual("abcd|efgh|ij", string.Join('|', wrapped.Select(line => line.Text)), "the wrapped lines");
        Assert.AreEqual("100|104|108", string.Join('|', wrapped.Select(line => line.Offset)), "their offsets");

        IReadOnlyList<ViewerLine> rows = ViewerText.Lines("abcdefghij\nxyz"u8, 100, ViewerEncoding.Utf8, 4, atEnd: true);
        Assert.AreEqual("cdefghij\r\nxy", ViewerText.Selected(rows, (100, 2), (111, 2)), "a wrapped line is copied as one line, a line end as CR LF");
        Assert.AreEqual("cdefghij\r\nxy", ViewerText.Selected(rows, (111, 2), (100, 2)), "the same, dragged upwards");
        Assert.AreEqual("bc", ViewerText.Selected(rows, (100, 1), (100, 3)), "inside one row");
        Assert.AreEqual(string.Empty, ViewerText.Selected(rows, (100, 1), (100, 1)), "nothing selected");

        byte[] longLine = [.. Enumerable.Repeat((byte)'x', 5_000)];
        IReadOnlyList<ViewerLine> split = ViewerText.Lines(longLine, 0, ViewerEncoding.Utf8, 0, atEnd: true);
        Assert.AreEqual(2, split.Count, "a 5,000 character line is two lines");
        Assert.AreEqual(4_096, split[0].Text.Length);
        Assert.AreEqual(904, split[1].Text.Length);

        byte[] before = [.. Encoding.UTF8.GetBytes(new string('a', 36)), (byte)'\n', (byte)'a', (byte)'b', (byte)'c'];
        Assert.AreEqual(137, ViewerText.LineStart(before, 140, ViewerEncoding.Utf8));
        byte[] fromStart = "abc"u8.ToArray();
        Assert.AreEqual(0, ViewerText.LineStart(fromStart, 3, ViewerEncoding.Utf8));
        byte[] noNewline = [.. Enumerable.Repeat((byte)'x', 70_000)];
        Assert.AreEqual(34_464, ViewerText.LineStart(noNewline, 100_000, ViewerEncoding.Utf8));

        byte[] emoji = Encoding.UTF8.GetBytes("a😀b\nc");
        IReadOnlyList<ViewerLine> emojiLines = ViewerText.Lines(emoji, 0, ViewerEncoding.Utf8, 0, atEnd: true);
        Assert.AreEqual(2, emojiLines.Count, "emoji: two lines");
        Assert.AreEqual("a😀b", emojiLines[0].Text);
        Assert.AreEqual(7, emojiLines[1].Offset, "the second line starts after the emoji's four bytes");
        Assert.AreEqual(1, emojiLines[1].Bytes);

        byte[] invalid = [0x61, 0xFF, 0x62, 0x0A, 0x63];
        IReadOnlyList<ViewerLine> invalidLines = ViewerText.Lines(invalid, 0, ViewerEncoding.Utf8, 0, atEnd: true);
        Assert.AreEqual(2, invalidLines.Count, "an invalid byte does not hide the next line");
        Assert.AreEqual("a\uFFFDb", invalidLines[0].Text, "it is one replacement character");
        Assert.AreEqual(4, invalidLines[1].Offset, "the second at offset 4");
        Assert.AreEqual((0L, 1_000), ViewerText.Window(0, 1_000), "a short file is its own window");
        Assert.AreEqual((134_464L, 131_072), ViewerText.Window(200_000, 1_000_000), "64 KiB behind and ahead");
        Assert.AreEqual((924_464L, 75_536), ViewerText.Window(990_000, 1_000_000), "the window stops at the end");

        byte[] cp437 = [0x0D, 0x0A, 0x09, 0x1A];
        IReadOnlyList<ViewerLine> cpLines = ViewerText.Lines(cp437, 0, ViewerEncoding.Cp437, 0, atEnd: true);
        Assert.AreEqual(2, cpLines.Count, "CP437: CRLF ends a line, tab and 0x1A do not");
        Assert.AreEqual("", cpLines[0].Text);
        Assert.AreEqual(new string(' ', 8) + "→", cpLines[1].Text);
    }
}
