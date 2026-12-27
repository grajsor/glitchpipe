using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class CommandLineTests
{
    private static SavedSession Saved(string name) => new() { Name = name, Host = "saved.lan", User = "me" };

    private static IReadOnlyList<CommandTarget> Parse(params string[] args) =>
        CommandLine.Parse(args, name => name.Equals("nas", StringComparison.OrdinalIgnoreCase) ? Saved("nas") : null).Targets;

    [TestMethod]
    public void Options_are_skipped_and_targets_kept()
    {
        IReadOnlyList<CommandTarget> targets = CommandLine.Parse(
            ["--size", "900x520", "--screenshot", "x.png", "nas"],
            name => name == "nas" ? Saved("nas") : null).Targets;
        Assert.AreEqual(1, targets.Count);
        Assert.AreEqual("nas", targets[0].Session?.Name);
    }

    [TestMethod]
    public void Drawer_and_new_are_switches()
    {
        ParsedCommandLine line = CommandLine.Parse(
            ["--drawer", "nas"],
            name => name == "nas" ? Saved("nas") : null);
        Assert.IsTrue(line.OpenDrawer);
        Assert.IsFalse(line.NewConnection);
        Assert.AreEqual("nas", line.Targets[0].Session?.Name);

        ParsedCommandLine fresh = CommandLine.Parse(["--new"], _ => null);
        Assert.IsFalse(fresh.OpenDrawer);
        Assert.IsTrue(fresh.NewConnection);
        Assert.AreEqual(0, fresh.Targets.Count);

        // Behind --link all words are the link's: whatever a web page puts in it, it never becomes a switch or a target.
        foreach (string[] link in (string[][])[["ssh://u@h", "--new"], ["ssh://u@h", "--drawer", "nas"], ["--new"], ["ssh://-oProxyCommand=x@h"], ["ssh://u:pw@h"], ["ssh://u@h/x"], ["ssh://u@h --new"], ["nas"]])
        {
            ParsedCommandLine opened = CommandLine.Parse(["--link", .. link], _ => Saved("nas"));
            string words = string.Join(' ', link);
            Assert.IsNotNull(opened.Link?.Refusal, words);
            Assert.IsFalse(opened.NewConnection || opened.OpenDrawer || opened.AfterUpdate, words);
            Assert.AreEqual(0, opened.Targets.Count, words);
            Assert.AreEqual(0, CommandLine.Switches(["--link", .. link]).Length, words);
        }
    }

    [TestMethod]
    public void A_saved_name_is_found_ignoring_case()
    {
        Assert.AreEqual("nas", Parse("NAS").Single().Session?.Name);
    }

    [TestMethod]
    public void Scheme_and_port_parse()
    {
        CommandTarget one = Parse("ssh://u@h:2222").Single();
        Assert.AreEqual(("u", "h", 2222), one.Target);
        CommandTarget two = Parse("SSH://u@h").Single();
        Assert.AreEqual(("u", "h", 22), two.Target);
        Assert.AreEqual(("sshtest", "nas.lan", 2200), CommandLine.TypedTarget("ssh://sshtest@nas.lan:2200")!.Target);
        Assert.IsNull(CommandLine.TypedTarget("nas"), "no @, not a target");
        Assert.IsNotNull(CommandLine.TypedTarget("u:pw@h")!.Error, "a password is refused");
    }

    [TestMethod]
    public void An_ipv6_host_is_bracketed()
    {
        Assert.AreEqual(("u", "::1", 2222), Parse("u@[::1]:2222").Single().Target);
    }

    [TestMethod]
    [DataRow("u:pw@h")]
    [DataRow("ssh://u:pw@h")]
    public void A_password_on_the_command_line_is_refused(string target)
    {
        CommandTarget one = Parse(target).Single();
        Assert.AreEqual("a password cannot go on the command line · type it in the tab", one.Error);
        Assert.IsNull(one.Session);
    }

    [TestMethod]
    public void An_unknown_option_is_refused()
    {
        Assert.AreEqual("unknown option --frob", Parse("--frob").Single().Error);
    }

    [TestMethod]
    public void A_bare_host_is_refused()
    {
        Assert.AreEqual("target must be user@host[:port]", Parse("h").Single().Error);
    }

    [TestMethod]
    public void Seventeen_targets_keep_sixteen_and_name_the_cap()
    {
        string[] args = [.. Enumerable.Range(1, 17).Select(i => $"u@h{i}")];
        IReadOnlyList<CommandTarget> targets = Parse(args);
        Assert.AreEqual(17, targets.Count);
        Assert.AreEqual(16, targets.Count(target => target.Target is not null));
        StringAssert.Contains(targets[^1].Error!, "at most 16");
    }

    [TestMethod]
    public void A_saved_name_beats_a_parse()
    {
        CommandTarget one = CommandLine.Parse(["u@h"], _ => Saved("u@h")).Targets.Single();
        Assert.AreEqual("u@h", one.Session?.Name);
        Assert.IsNull(one.Target);
    }
}
