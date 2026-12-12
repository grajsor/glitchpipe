using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>What a tab pill says (PLAN.md 5, 7): the settings' tab title, with the host for a tab that has no saved session.</summary>
[TestClass]
public sealed class TabTitlesTests
{
    [TestMethod]
    [DataRow(TabTitleMode.UserAtHost, "bmr@192.168.0.8")]
    [DataRow(TabTitleMode.UserAtName, "bmr@pi")]
    [DataRow(TabTitleMode.Name, "pi")]
    [DataRow(TabTitleMode.Host, "192.168.0.8")]
    public void Each_mode_says_what_it_names(TabTitleMode mode, string expected) =>
        Assert.AreEqual(expected, TabTitles.For(mode, "bmr", "192.168.0.8", "pi"));

    [TestMethod]
    [DataRow(TabTitleMode.UserAtName)]
    [DataRow(TabTitleMode.Name)]
    public void A_tab_without_a_saved_session_shows_the_host(TabTitleMode mode) =>
        Assert.AreEqual("192.168.0.8", TabTitles.For(mode, "bmr", "192.168.0.8", string.Empty));

    [TestMethod]
    public void Host_needs_no_name()
    {
        Assert.AreEqual("192.168.0.8", TabTitles.For(TabTitleMode.Host, "bmr", "192.168.0.8", string.Empty));
        Assert.AreEqual("pwsh", TabTitles.ForLocal(TabTitleMode.UserAtHost, "pwsh", "ps"));
        Assert.AreEqual("ps", TabTitles.ForLocal(TabTitleMode.Name, "pwsh", "ps"));
        Assert.AreEqual("ps", TabTitles.ForLocal(TabTitleMode.UserAtName, "pwsh", "ps"));
        Assert.AreEqual("pwsh", TabTitles.ForLocal(TabTitleMode.Name, "pwsh", ""));
    }
}
