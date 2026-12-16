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

    [TestMethod]
    public void Utf16_and_astral_lines_keep_their_byte_offsets()
    {
        IReadOnlyList<ViewerLine> le = ViewerText.Lines(Encoding.Unicode.GetBytes("a😀b\nc"), 0, ViewerEncoding.Utf16Le, 0, atEnd: true);
        Assert.AreEqual("a😀b|c", string.Join('|', le.Select(line => line.Text)));
        Assert.AreEqual("0|10", string.Join('|', le.Select(line => line.Offset)), "two bytes per UTF-16 unit: a, the emoji's pair, b, LF");
        Assert.AreEqual("10|2", string.Join('|', le.Select(line => line.Bytes)));

        IReadOnlyList<ViewerLine> wrapped = ViewerText.Lines(Encoding.Unicode.GetBytes("a😀b😀c\n"), 0, ViewerEncoding.Utf16Le, 2, atEnd: true);
        Assert.AreEqual("a😀|b😀|c", string.Join('|', wrapped.Select(line => line.Text)), "a wrap never splits a surrogate pair");
        Assert.AreEqual("0|6|12", string.Join('|', wrapped.Select(line => line.Offset)));

        IReadOnlyList<ViewerLine> utf8 = ViewerText.Lines(Encoding.UTF8.GetBytes("a😀b"), 0, ViewerEncoding.Utf8, 1, atEnd: true);
        Assert.AreEqual("a|😀|b", string.Join('|', utf8.Select(line => line.Text)), "nor in UTF-8");
        Assert.AreEqual("0|1|5", string.Join('|', utf8.Select(line => line.Offset)));

        byte[] bomLe = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("a\n")];
        Assert.AreEqual("a", ViewerText.Lines(bomLe, 0, ViewerEncoding.Utf16Le, 0, atEnd: true)[0].Text, "the file's own BOM is not text");
        ViewerLine inside = ViewerText.Lines(bomLe, 4096, ViewerEncoding.Utf16Le, 0, atEnd: true)[0];
        Assert.AreEqual("\uFEFFa", inside.Text, "U+FEFF inside the file is a character");
        Assert.AreEqual(4096L, inside.Offset);
        byte[] bomUtf8 = [0xEF, 0xBB, 0xBF, .. "a\n"u8];
        Assert.AreEqual("\uFEFFa", ViewerText.Lines(bomUtf8, 100, ViewerEncoding.Utf8, 0, atEnd: true)[0].Text, "the same in UTF-8");

        ViewerLine odd = ViewerText.Lines([.. Encoding.Unicode.GetBytes("ab"), 0x41], 0, ViewerEncoding.Utf16Le, 0, atEnd: true).Single();
        Assert.AreEqual("ab\uFFFD", odd.Text, "a stray last byte shows as one replacement character");
        Assert.AreEqual(5, odd.Bytes, "and no row claims bytes past the end");

        IReadOnlyList<ViewerLine> cut = ViewerText.Lines([.. Encoding.Unicode.GetBytes("abc"), 0x41], 1000, ViewerEncoding.Utf16Le, 2, atEnd: false);
        Assert.AreEqual("ab", string.Join('|', cut.Select(line => line.Text)), "a window that stops inside a unit leaves the half unit to the next one, not a U+FFFD row");
    }

    [TestMethod]
    public void A_window_skips_its_partial_line_in_whole_units()
    {
        Assert.AreEqual(0, ViewerText.PartialLineLength("ab\ncd"u8, 0, ViewerEncoding.Utf8), "a window at the file's start skips nothing");
        Assert.AreEqual(4, ViewerText.PartialLineLength("ab\r\ncd"u8, 7, ViewerEncoding.Utf8), "CR LF is one line end");
        Assert.AreEqual(0, ViewerText.PartialLineLength("abc"u8, 7, ViewerEncoding.Utf8), "no line end: the window is the line");
        Assert.AreEqual(6, ViewerText.PartialLineLength(Encoding.Unicode.GetBytes("\u010Ax\ny"), 1000, ViewerEncoding.Utf16Le), "U+010A's 0x0A byte is not a line end");
        Assert.AreEqual(8, ViewerText.PartialLineLength(Encoding.BigEndianUnicode.GetBytes("\u0D0Ax\r\ny"), 1000, ViewerEncoding.Utf16Be), "nor U+0D0A's 0x0D, big-endian");
        Assert.AreEqual(7, ViewerText.PartialLineLength([0x00, .. Encoding.Unicode.GetBytes("ab\ncd")], 1001, ViewerEncoding.Utf16Le), "an odd start is aligned first");
        Assert.AreEqual(1, ViewerText.PartialLineLength([0x00, .. Encoding.Unicode.GetBytes("abc")], 1001, ViewerEncoding.Utf16Le), "and stays aligned with no line end");
    }
}
