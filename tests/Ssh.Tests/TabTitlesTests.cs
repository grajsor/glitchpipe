using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>What a tab pill says (PLAN.md 5, 7): the settings' tab title, with user@host for a tab that has no saved session.</summary>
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
    public void A_tab_without_a_saved_session_falls_back_to_user_at_host(TabTitleMode mode) =>
        Assert.AreEqual("bmr@192.168.0.8", TabTitles.For(mode, "bmr", "192.168.0.8", string.Empty));

    [TestMethod]
    public void Host_needs_no_name() =>
        Assert.AreEqual("192.168.0.8", TabTitles.For(TabTitleMode.Host, "bmr", "192.168.0.8", string.Empty));
}
