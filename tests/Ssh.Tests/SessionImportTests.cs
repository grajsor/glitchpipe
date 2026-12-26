using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SessionImportTests
{
    private static SavedSession S(string name, string host = "h.lan", string user = "bmr", int port = 22, string folder = "", string jump = "") =>
        new() { Name = name, Host = host, User = user, Port = port, Folder = folder, Jump = jump, Auth = SavedSessionAuth.Password };

    private static string Names(IEnumerable<PlannedImport> plan) => string.Join(" | ", plan.Select(row => row.Session.Name));

    private static ImportCandidate C(SavedSession session, string? refusal = null) => new(session, [], refusal);

    [TestMethod]
    public void A_jump_host_outside_the_import_is_noted()
    {
        PlannedImport row = SessionImport.Plan([S("bastion", host: "old.lan")], [C(S("inner", jump: "Bastion"))]).Single();
        Assert.IsTrue(row.CanSelect, "a note, not a refusal");
        CollectionAssert.Contains(row.Notes.ToArray(), "jump host Bastion not in this import · the saved one is used");

        row = SessionImport.Plan([], [C(S("inner", jump: "bastion"))]).Single();
        Assert.IsTrue(row.CanSelect);
        CollectionAssert.Contains(row.Notes.ToArray(), "jump host bastion not in this import or saved here");

        IReadOnlyList<PlannedImport> plan = SessionImport.Plan(
            [S("bastion", host: "a.lan"), S("bastion (2)", host: "b.lan")],
            [C(S("bastion", host: "b.lan")), C(S("inner", jump: "bastion"))]);
        Assert.IsTrue(plan[0].AlreadySaved);
        Assert.AreEqual("bastion (2)", plan[1].Session.Jump, "the copy already saved, not the other bastion");
        Assert.AreEqual(0, plan[1].Notes.Count, "a jump host in the import needs no note");

        SavedSession dc = S("dc", host: "dc.lan", port: 3389) with { Protocol = SessionProtocol.Rdp };
        row = SessionImport.Plan([dc], [C(S("inner", jump: "dc"))]).Single();
        Assert.IsFalse(row.CanSelect, "a saved rdp session cannot be the jump host");
        Assert.AreEqual("jump host must be an ssh session", row.Notes[0]);
        plan = SessionImport.Plan([], [C(dc), C(S("inner", jump: "dc"))]);
        Assert.IsFalse(plan[1].CanSelect, "nor an imported one");
        Assert.AreEqual("jump host must be an ssh session", plan[1].Notes[0]);
    }

    [TestMethod]
    public void A_security_setting_is_named_before_the_others()
    {
        string[] changed = ["interfaceFont", "terminalFont", "terminalFontSize", "tabTitle", "tabFont", "cursorShape", "cursorBlink", "agentForwarding"];
        var before = new AppSettings();
        AppSettings after = before with { AgentForwarding = true };
        Assert.AreEqual(
            "settings: agentForwarding on · interfaceFont, terminalFont, terminalFontSize, tabTitle, tabFont, cursorShape and 1 more change",
            SessionImport.SettingsNote(before, after, changed, []));
        Assert.AreEqual("settings: nothing changes", SessionImport.SettingsNote(before, before, [], []));
        string[] oneChanged = ["bell"];
        string[] oneRefused = ["terminalFontSize"];
        Assert.AreEqual(
            "settings: bell change · settings: terminalFontSize not read · yours kept",
            SessionImport.SettingsNote(before, after, oneChanged, oneRefused));
    }

    [TestMethod]
    [DataRow(@"\\server\share\key")]
    [DataRow(@"~/\\server\share\key")]
    [DataRow(@"%SSH_TEST_SHARE%\key")]
    public void A_network_key_path_is_not_probed(string keyPath)
    {
        SavedSession session = S("net", host: "h.lan") with
        {
            Auth = SavedSessionAuth.Key,
            KeyPath = keyPath,
        };
        bool probed = false;

        IReadOnlyList<PlannedImport> plan;
        Environment.SetEnvironmentVariable("SSH_TEST_SHARE", @"\\server\share");
        try
        {
            plan = SessionImport.Plan(
                [],
                [C(session)],
                _ =>
                {
                    probed = true;
                    return true;
                });
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_TEST_SHARE", null);
        }

        PlannedImport row = plan.Single();
        Assert.IsFalse(probed, "a network key path is never opened or checked");
        CollectionAssert.Contains(row.Notes.ToList(), "key path is on a network share · not checked here");
    }

    [TestMethod]
    public void A_securecrt_network_key_path_is_planned_once()
    {
        const string text = """
            S:"Hostname"=net.lan
            S:"Identity Filename V2"=\\host\share\id
            S:"SSH2 Authentications V2"=publickey
            """;
        var context = new SecureCrtContext(
            string.Empty,
            _ => null,
            path =>
            {
                Assert.Fail($"probed {path}");
                return false;
            },
            HasDefaultKeys: false);
        ImportCandidate candidate = SecureCrtImport.Parse("net.ini", text, context);
        bool exists = false;

        PlannedImport row = SessionImport.Plan(
            [],
            [candidate],
            _ =>
            {
                exists = true;
                return true;
            }).Single();

        Assert.IsFalse(exists, "the plan never probes a network key path");
        Assert.AreEqual("key path is on a network share · not checked here", string.Join(" · ", row.Notes));
    }

    [TestMethod]
    public void Same_name_and_connection_is_already_saved()
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan([S("web", folder: "mine")], [C(S("WEB", folder: "theirs"))]);
        PlannedImport row = plan.Single();
        Assert.IsTrue(row.AlreadySaved, "the folder is not compared, the name not by case");
        Assert.IsFalse(row.CanSelect);
        Assert.AreEqual("already saved", string.Join(" · ", row.Notes));
    }

    [TestMethod]
    public void Same_name_other_connection_is_renamed()
    {
        PlannedImport row = SessionImport.Plan([S("db", host: "a.lan")], [C(S("db", host: "b.lan"))]).Single();
        Assert.IsTrue(row.CanSelect);
        Assert.AreEqual("db (2)", row.Session.Name);
        Assert.AreEqual("imported as 'db (2)'", row.Notes[0]);
    }

    [TestMethod]
    public void Importing_a_renamed_session_again_finds_its_copy()
    {
        PlannedImport row = SessionImport.Plan([S("db", host: "a.lan"), S("db (2)", host: "b.lan")], [C(S("db", host: "b.lan"))]).Single();
        Assert.IsTrue(row.AlreadySaved);
        Assert.AreEqual("already saved as 'db (2)'", row.Notes[0]);
    }

    [TestMethod]
    public void A_rename_skips_names_taken_by_saved_sessions_and_the_batch()
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan(
            [S("db", host: "a.lan"), S("db (2)", host: "x.lan")],
            [C(S("db", host: "b.lan")), C(S("db", host: "c.lan"))]);
        Assert.AreEqual("db (3) | db (4)", Names(plan));
    }

    [TestMethod]
    public void A_clash_inside_the_batch_renames_the_second()
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan([], [C(S("a", host: "1.lan")), C(S("a", host: "2.lan")), C(S("j", jump: "a"))]);
        Assert.AreEqual("a | a (2) | j", Names(plan));
        Assert.AreEqual("a", plan[2].Session.Jump, "the first a keeps its name, so the jump host stays");
    }

    [TestMethod]
    public void A_jump_host_follows_its_rename()
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan(
            [S("bastion", host: "old.lan")],
            [C(S("bastion", host: "new.lan")), C(S("inner", jump: "bastion"))]);
        Assert.AreEqual("bastion (2)", plan[0].Session.Name);
        Assert.AreEqual("bastion (2)", plan[1].Session.Jump);
    }

    [TestMethod]
    public void A_jump_to_an_already_saved_host_keeps_its_name()
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan([S("bastion")], [C(S("bastion")), C(S("inner", jump: "bastion"))]);
        Assert.IsTrue(plan[0].AlreadySaved);
        Assert.AreEqual("bastion", plan[1].Session.Jump);
    }

    [TestMethod]
    public void Refused_and_invalid_rows_cannot_be_ticked()
    {
        IReadOnlyList<PlannedImport> plan = SessionImport.Plan([], [C(S("r"), "not ssh"), C(S("bad", host: "a b"))]);
        Assert.IsFalse(plan[0].CanSelect);
        Assert.AreEqual("not ssh", plan[0].Notes[0]);
        Assert.IsFalse(plan[1].CanSelect);
        StringAssert.StartsWith(plan[1].Notes[0], "host must be");

        plan = SessionImport.Plan([], [C(S("nas") with { WakeMac = "9c:6b:00:86:08:9e" }), C(S("odd", host: "nas&ver") with { WakeMac = "9c:6b:00:86:08:9e" })]);
        Assert.AreEqual("wakes a host", string.Join(" · ", plan[0].Does));
        Assert.IsFalse(plan[1].CanSelect, "a host the wake program is not given");
        Assert.AreEqual("the host has characters no host name has", plan[1].Notes[0]);
    }

    [TestMethod]
    public void A_missing_key_is_noted_but_importable()
    {
        var session = new SavedSession { Name = "k", Host = "h.lan", Auth = SavedSessionAuth.Key, KeyPath = @"C:\nowhere\" + Guid.NewGuid().ToString("N") };
        PlannedImport row = SessionImport.Plan([], [C(session)]).Single();
        Assert.IsTrue(row.CanSelect);
        CollectionAssert.Contains(row.Notes.ToArray(), "key not found here");
    }

    [TestMethod]
    public void Ssh_config_options_reach_the_session()
    {
        var host = new SshConfigHost("web", "web.lan", 2200, "root", "~/.ssh/id_web", [], null, "bastion")
        {
            Forwards = ["L 8080:web:80"],
            KeepAlive = 15,
            Compression = true,
            ForwardAgent = true,
            ForwardX11 = true,
            Environment = [new("A", "1"), new("B", "2")],
        };
        ImportCandidate candidate = SessionImport.FromSshConfig(new SshConfigResult([host], [])).Candidates.Single();
        Assert.AreEqual("L 8080:web:80", candidate.Session.Forwards);
        Assert.AreEqual(15, candidate.Session.KeepAlive);
        Assert.IsTrue(candidate.Session.Compression);
        Assert.IsTrue(candidate.Session.ForwardAgent);
        Assert.AreEqual("localhost:0", candidate.Session.X11);
        Assert.AreEqual("A=1\nB=2", candidate.Session.Environment);
    }

    [TestMethod]
    public void Ssh_config_hosts_become_key_sessions()
    {
        var config = new SshConfigResult(
            [new SshConfigHost("web", "web.lan", 2200, "root", "~/.ssh/id_web", ["forwarding not imported"], null, "bastion")],
            ["Match blocks are not imported"]);
        ImportResult result = SessionImport.FromSshConfig(config);
        ImportCandidate candidate = result.Candidates.Single();
        Assert.AreEqual(SavedSessionAuth.Key, candidate.Session.Auth);
        Assert.AreEqual("web.lan", candidate.Session.Host);
        Assert.AreEqual(2200, candidate.Session.Port);
        Assert.AreEqual("~/.ssh/id_web", candidate.Session.KeyPath);
        Assert.AreEqual("bastion", candidate.Session.Jump);
        Assert.AreEqual("forwarding not imported", string.Join(" · ", candidate.Notes));
        Assert.AreEqual("Match blocks are not imported", string.Join(" · ", result.Notes));
    }

    [TestMethod]
    public void Unique_name_replaces_a_number_suffix_and_fits_60()
    {
        Assert.AreEqual("db (2)", SavedSession.UniqueName("db", _ => false));
        Assert.AreEqual("db (3)", SavedSession.UniqueName("db (2)", name => name == "db (2)"));
        Assert.AreEqual("x (2) (2)", SavedSession.UniqueName("x (2) (5)", _ => false), "only the last suffix is replaced");
        string longName = new('n', 60);
        string unique = SavedSession.UniqueName(longName, _ => false);
        Assert.IsTrue(unique.Length <= 60, unique);
    }
}
