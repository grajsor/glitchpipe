using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SecureCrtImportTests
{
    private const string KeyDir = @"C:\Users\me\AppData\Roaming\VanDyke";

    private static SecureCrtContext Context(bool keyExists = true, bool defaultKeys = false, string global = @"${VDS_SSH_DATA_PATH}\Identity") => new(
        global,
        name => name switch
        {
            "VDS_SSH_DATA_PATH" => KeyDir,
            "VDS_CONFIG_PATH" => KeyDir + @"\Config",
            _ => null,
        },
        _ => keyExists,
        defaultKeys);

    /// <summary>A context whose <c>FileExists</c> fails the test the moment it is called.</summary>
    private static SecureCrtContext NeverProbed(bool defaultKeys = true) => new(
        string.Empty,
        _ => null,
        path =>
        {
            Assert.Fail($"probed {path}");
            return false;
        },
        defaultKeys);

    // As SecureCRT writes them: a BOM, typed lines, and a Z: table continued on indented lines.
    private const string Full = "\uFEFF" + """
        S:"Username"=deploy
        S:"Protocol Name"=SSH2
        D:"Forward X11"=00000001
        S:"Hostname"=web.lan
        S:"Firewall Name"=Session:060\bastion ++ jump
        D:"[SSH2] Port"=00000898
        D:"Use Global Public Key"=00000000
        S:"Identity Filename V2"=${VDS_SSH_DATA_PATH}\Identity-web::rawkey
        S:"SSH2 Authentications V2"=publickey,keyboard-interactive
        D:"Enable Agent Forwarding"=00000001
        D:"Idle NO-OP Check"=00000001
        D:"Idle NO-OP Timeout"=0000003c
        Z:"Port Forward Table V2"=00000000
        S:"Emulation"=Xterm
        """;

    [TestMethod]
    public void A_full_session_maps_every_setting()
    {
        ImportCandidate candidate = SecureCrtImport.Parse(@"060\web.ini", Full.Replace("\n", "\r\n", StringComparison.Ordinal), Context());
        SavedSession session = candidate.Session;
        Assert.IsNull(candidate.Refusal);
        Assert.AreEqual("web", session.Name);
        Assert.AreEqual("060", session.Folder);
        Assert.AreEqual("web.lan", session.Host);
        Assert.AreEqual(2200, session.Port, "the port is hex");
        Assert.AreEqual("deploy", session.User);
        Assert.IsFalse(session.AskUser);
        Assert.AreEqual(SavedSessionAuth.Key, session.Auth);
        Assert.AreEqual(KeyDir + @"\Identity-web", session.KeyPath, "the variable expanded, ::rawkey dropped");
        Assert.AreEqual("localhost:0", session.X11);
        Assert.IsTrue(session.ForwardAgent);
        Assert.AreEqual(60, session.KeepAlive);
        Assert.AreEqual("bastion ++ jump", session.Jump, "a session firewall is the jump host");
        Assert.AreEqual("goes through jump host bastion ++ jump", string.Join(" · ", candidate.Notes));
        Assert.IsTrue(SavedSession.TryValidate(session, out string error), error);
    }

    [TestMethod]
    public void The_global_key_is_used_when_the_session_says_so()
    {
        string text = """
            S:"Hostname"=a.lan
            D:"Use Global Public Key"=00000001
            S:"Identity Filename V2"=C:\ignored
            """;
        SavedSession session = SecureCrtImport.Parse("a.ini", text, Context()).Session;
        Assert.AreEqual(SavedSessionAuth.Key, session.Auth, "no auth list, a key: publickey");
        Assert.AreEqual(KeyDir + @"\Identity", session.KeyPath);
        Assert.AreEqual(string.Empty, session.Folder);
    }

    [TestMethod]
    public void A_public_key_path_means_the_private_key_beside_it()
    {
        string text = """
            S:"Hostname"=a.lan
            S:"Identity Filename V2"=C:\keys\Identity.pub
            """;
        Assert.AreEqual(@"C:\keys\Identity", SecureCrtImport.Parse("a.ini", text, Context()).Session.KeyPath);
    }

    [TestMethod]
    public void A_key_missing_here_falls_back_to_default_keys_or_a_password()
    {
        const string text = """
            S:"Hostname"=a.lan
            D:"Use Global Public Key"=00000001
            """;
        ImportCandidate withDefaults = SecureCrtImport.Parse("a.ini", text, Context(keyExists: false, defaultKeys: true));
        Assert.AreEqual(SavedSessionAuth.Key, withDefaults.Session.Auth);
        Assert.AreEqual(string.Empty, withDefaults.Session.KeyPath);
        Assert.AreEqual("SecureCRT key Identity not found here: uses the default keys", withDefaults.Notes.Single());

        ImportCandidate without = SecureCrtImport.Parse("a.ini", text, Context(keyExists: false, defaultKeys: false));
        Assert.AreEqual(SavedSessionAuth.Password, without.Session.Auth);
        Assert.AreEqual("SecureCRT key Identity not found here: password auth", without.Notes.Single());
    }

    [TestMethod]
    [DataRow(@"\\host\share\id")]
    [DataRow(@"//host/share/id")]
    [DataRow(@"\\host\share\id.pub")]
    public void A_network_key_path_is_never_probed(string keyPath)
    {
        string expected = keyPath.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? keyPath[..^4] : keyPath;
        string text = $"""
            S:"Hostname"=a.lan
            S:"Identity Filename V2"={keyPath}
            S:"SSH2 Authentications V2"=publickey,password
            """;

        ImportCandidate candidate = SecureCrtImport.Parse("a.ini", text, NeverProbed());

        Assert.AreEqual(SavedSessionAuth.Key, candidate.Session.Auth);
        Assert.AreEqual(expected, candidate.Session.KeyPath);
        Assert.IsFalse(
            candidate.Notes.Any(note => note.Contains("not found here", StringComparison.Ordinal)),
            "a network path is not a missing local key; the preview plan adds the network note");
    }

    [TestMethod]
    [DataRow(@"\\?\C:\id")]
    [DataRow(@"//./pipe/x")]
    public void A_device_key_path_is_never_probed(string keyPath)
    {
        string text = $"""
            S:"Hostname"=a.lan
            S:"Identity Filename V2"={keyPath}
            S:"SSH2 Authentications V2"=publickey,password
            """;

        ImportCandidate candidate = SecureCrtImport.Parse("a.ini", text, NeverProbed(defaultKeys: true));

        Assert.AreEqual(SavedSessionAuth.Key, candidate.Session.Auth, "the fallback is the default keys");
        Assert.AreEqual(string.Empty, candidate.Session.KeyPath);
        Assert.AreEqual(
            $"SecureCRT key path not supported: {keyPath}: uses the default keys",
            string.Join(" · ", candidate.Notes));
    }

    [TestMethod]
    [DataRow("keyboard-interactive,publickey", SavedSessionAuth.Password)]
    [DataRow("password", SavedSessionAuth.Password)]
    [DataRow("gssapi,publickey", SavedSessionAuth.Kerberos)]
    [DataRow("publickey,gssapi", SavedSessionAuth.Key)]
    public void The_first_auth_method_decides(string methods, SavedSessionAuth expected)
    {
        string text = $"""
            S:"Hostname"=a.lan
            S:"SSH2 Authentications V2"={methods}
            S:"Identity Filename V2"=C:\keys\id
            """;
        Assert.AreEqual(expected, SecureCrtImport.Parse("a.ini", text, Context()).Session.Auth);
    }

    [TestMethod]
    public void No_auth_list_and_no_key_is_a_password_and_no_user_asks()
    {
        SavedSession session = SecureCrtImport.Parse("a.ini", "S:\"Hostname\"=a.lan\nS:\"Username\"=", Context(global: "")).Session;
        Assert.AreEqual(SavedSessionAuth.Password, session.Auth);
        Assert.IsTrue(session.AskUser);
    }

    [TestMethod]
    public void An_rdp_session_imports_its_settings()
    {
        const string text = """
            S:"Protocol Name"=RDP
            S:"Hostname"=pc.lan
            D:"RDP Redirect Drives"=00000001
            D:"RDP Redirect Audio"=00000002
            D:"RDP Redirect Keyboard Shortcuts"=00000000
            D:"RDP Redirect Clipboard"=00000000
            D:"RDP Redirect Printers"=00000000
            D:"RDP Allow Smart Card Authentication"=00000001
            S:"Firewall Name"=Session:work\bastion
            """;
        ImportCandidate candidate = SecureCrtImport.Parse("desktop.ini", text, Context());
        SavedSession session = candidate.Session;
        Assert.IsNull(candidate.Refusal);
        Assert.AreEqual(SessionProtocol.Rdp, session.Protocol);
        Assert.AreEqual(3389, session.Port);
        Assert.AreEqual("pc.lan", session.Host);
        Assert.AreEqual(SavedSessionAuth.Password, session.Auth);
        Assert.IsTrue(session.AskUser);
        Assert.AreEqual(new RdpSettings
        {
            Drives = true,
            Audio = RdpAudio.Off,
            Keys = RdpKeys.Here,
            Clipboard = false,
            Printers = false,
            SmartCards = true,
        }, session.Rdp);
        Assert.AreEqual("bastion", session.Jump);
        Assert.IsTrue(SavedSession.TryValidate(session, out string error), error);
    }

    [TestMethod]
    public void An_rdp_host_may_carry_its_port()
    {
        SavedSession session = SecureCrtImport.Parse("desktop.ini", """
            S:"Protocol Name"=RDP
            S:"Hostname"=pc.lan:3390
            """, Context()).Session;
        Assert.AreEqual("pc.lan", session.Host);
        Assert.AreEqual(3390, session.Port);
    }

    [TestMethod]
    public void An_rdp_credential_and_the_admin_console_are_noted()
    {
        ImportCandidate candidate = SecureCrtImport.Parse("desktop.ini", """
            S:"Protocol Name"=RDP
            S:"Hostname"=pc.lan
            S:"Credential Title"=Work
            D:"RDP Connect To Administrative Console"=00000001
            """, Context());
        string notes = string.Join(" · ", candidate.Notes);
        StringAssert.Contains(notes, "uses SecureCRT credential Work: enter user and password");
        StringAssert.Contains(notes, "administrative console not imported");
    }

    [TestMethod]
    public void Other_protocols_firewalls_and_forwards()
    {
        Assert.AreEqual("SSH1 session, not ssh", SecureCrtImport.Parse("o.ini", "S:\"Protocol Name\"=SSH1\nS:\"Hostname\"=pc", Context()).Refusal);
        Assert.AreEqual("no host name", SecureCrtImport.Parse("e.ini", "S:\"Protocol Name\"=SSH2", Context()).Refusal);

        string text = """
            S:"Hostname"=a.lan
            S:"Firewall Name"=TOR
            Z:"Port Forward Table V2"=00000001
             web
            """;
        ImportCandidate candidate = SecureCrtImport.Parse("a.ini", text, Context(global: ""));
        Assert.AreEqual(string.Empty, candidate.Session.Jump);
        StringAssert.Contains(string.Join(" · ", candidate.Notes), "firewall TOR not imported");
        StringAssert.Contains(string.Join(" · ", candidate.Notes), "forwarding not imported");
    }

    [TestMethod]
    public void An_unknown_variable_is_noted()
    {
        string text = """
            S:"Hostname"=a.lan
            S:"Identity Filename V2"=${NOPE}\id
            S:"SSH2 Authentications V2"=publickey
            """;
        ImportCandidate candidate = SecureCrtImport.Parse("a.ini", text, Context());
        StringAssert.Contains(string.Join(" · ", candidate.Notes), "uses unknown ${NOPE}");
        Assert.AreEqual(string.Empty, candidate.Session.KeyPath);
    }

    [TestMethod]
    public void Nested_folders_join_and_long_ones_keep_the_last_part()
    {
        Assert.AreEqual("work/prod", SecureCrtImport.Parse(@"work\prod\a.ini", "S:\"Hostname\"=a", Context(global: "")).Session.Folder);
        ImportCandidate deep = SecureCrtImport.Parse(@"aaaaaaaaaaaaaaaaaaaa\bbbbbbbbbbbbbbbbbbbb\prod\a.ini", "S:\"Hostname\"=a", Context(global: ""));
        Assert.AreEqual("prod", deep.Session.Folder);
        StringAssert.Contains(string.Join(" · ", deep.Notes), "is too long: prod");
    }

    [TestMethod]
    public void SecureCRT_skips_an_oversized_file()
    {
        string root = Path.Combine(Path.GetTempPath(), "ssh-crt-" + Guid.NewGuid().ToString("N"));
        string sessions = Path.Combine(root, "Sessions");
        Directory.CreateDirectory(sessions);
        try
        {
            File.WriteAllText(Path.Combine(sessions, "good.ini"), "S:\"Hostname\"=good.lan\nS:\"Username\"=u");
            File.WriteAllText(Path.Combine(sessions, "huge.ini"), new string('x', 1024 * 1024 + 1));
            ImportResult result = SecureCrtImport.Load(root);
            Assert.AreEqual(1, result.Candidates.Count, "the good file is kept");
            Assert.AreEqual("good", result.Candidates[0].Session.Name);
            StringAssert.Contains(string.Join(" · ", result.Notes), "some SecureCRT files could not be read · skipped");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("Default.ini", true)]
    [DataRow("Default_RDP.ini", true)]
    [DataRow("__FolderData__.ini", true)]
    [DataRow(@"060\__FolderData__.ini", true)]
    [DataRow(@"060\Default.ini", false)]
    [DataRow("web.ini", false)]
    public void Folder_data_and_defaults_are_not_sessions(string path, bool skipped)
    {
        Assert.AreEqual(skipped, SecureCrtImport.IsNotASession(path));
    }
}
