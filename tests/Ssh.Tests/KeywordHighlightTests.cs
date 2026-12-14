using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class KeywordHighlightTests
{
    [TestMethod]
    public void Lines_parse_match_and_make_the_controls_list()
    {
        CollectionAssert.AreEqual(
            new[] { ("error", false), ("no space left", true), ("/open", false) },
            KeywordHighlight.Parse("  error  /no space left/ /open ").ToArray());
        var on = new AppSettings
        {
            HighlightKeywords = true, ColorScheme = ColorScheme.Campbell,
            HighlightRed = "error /fail(ed)?/", HighlightYellow = "warn warning",
            HighlightGreen = "", HighlightCyan = "ok",
        };
        Assert.AreEqual(
            "E74856\tw\terror\nE74856\tr\tfail(ed)?\nF9F1A5\tw\twarn\nF9F1A5\tw\twarning\n61D6D6\tw\tok",
            KeywordHighlight.Spec(on));
        Assert.AreEqual("", KeywordHighlight.Spec(on with { HighlightKeywords = false }), "off sends nothing");
        CollectionAssert.AreEqual(
            new[] { (0, 5, 0xE74856), (13, 5, 0xE74856), (20, 7, 0xF9F1A5), (28, 6, 0xE74856), (35, 2, 0x61D6D6) },
            KeywordHighlight.Match("ERROR errors error: warning failed OK", on).ToArray(),
            "whole words, case ignored, the longest at a place, a regex hit; not errors");
        Assert.IsFalse(AppSettings.TryValidate(on with { HighlightRed = "/(unclosed/" }, out string error));
        StringAssert.StartsWith(error, "highlight red: /(unclosed/ is not a valid regex");
    }
}
