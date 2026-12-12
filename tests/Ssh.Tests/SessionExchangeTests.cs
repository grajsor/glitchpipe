using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SessionExchangeTests
{
    // The minimum a file may carry, so the tests stay fast.
    private const int Fast = SessionExchange.MinIterations;
    private static readonly DateTimeOffset When = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

    private static SavedSession Full() => new()
    {
        Name = "web",
        Folder = "work",
        Host = "web.lan",
        Port = 2200,
        User = "deploy",
        AskUser = false,
        Auth = SavedSessionAuth.Key,
        KeyPath = "~/.ssh/id_web",
        Terminal = TerminalTypes.Xterm,
        Startup = true,
        Font = "Consolas",
        FontSize = 12,
        KeepAlive = 15,
        Compression = true,
        Environment = "LANG=C\nTZ=UTC",
        Forwards = "L 8080:localhost:80\nD 1080",
        Proxy = "socks5://px@proxy.lan:1080",
        Jump = "bastion",
        ForwardAgent = true,
        X11 = "localhost:0",
        DelegateKerberos = true,
    };

    private static SavedSession Rdp() => new()
    {
        Name = "dc",
        Folder = "work",
        Host = "dc.lan",
        Port = SavedSession.DefaultRdpPort,
        User = @"CORP\bmr",
        Auth = SavedSessionAuth.Password,
        Protocol = SessionProtocol.Rdp,
        Rdp = new RdpSettings { Clipboard = false, Drives = true, Audio = RdpAudio.Off, Keys = RdpKeys.FullScreen },
    };

    [TestMethod]
    public void Every_field_round_trips()
    {
        SavedSession session = Full();
        SavedSession rdp = Rdp();
        SessionExchangeFile file = SessionExchange.Read(SessionExchange.Write([session, rdp], null, null, When));
        CollectionAssert.AreEqual(new[] { session, rdp }, file.Candidates.Select(candidate => candidate.Session).ToArray());
        Assert.IsNull(file.Candidates[0].Refusal);
        Assert.IsNull(file.Candidates[1].Refusal);
        Assert.IsNull(file.Secrets);
        Assert.AreEqual(When, file.Exported);
    }

    [TestMethod]
    public void A_version_1_file_is_still_read()
    {
        const string version1 = """
            {"format":"shh-sessions","version":1,"sessions":[
              {"name":"web","folder":"work","host":"web.lan","port":22,"user":"deploy",
               "auth":"key","keyPath":"","terminal":"xterm-256color"}]}
            """;
        SessionExchangeFile file = SessionExchange.Read(version1);
        SavedSession session = file.Candidates.Single().Session!;
        Assert.AreEqual("web", session.Name);
        Assert.AreEqual(SessionProtocol.Ssh, session.Protocol);
        Assert.IsNull(file.Candidates.Single().Refusal);
    }

    [TestMethod]
    public void Without_passwords_the_file_has_no_secrets_block()
    {
        string text = SessionExchange.Write([Full()], null, null, When);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        Assert.AreEqual("shh-sessions", (string?)root["format"]);
        Assert.AreEqual(2, (int?)root["version"]);
        Assert.IsFalse(root.ContainsKey("secrets"));
    }

    [TestMethod]
    public void Rdp_passwords_travel_under_their_target()
    {
        SavedSession rdp = Rdp() with { Port = 3390 };
        string text = SessionExchange.Write(
            [rdp], new Dictionary<string, string> { ["rdp:CORP\\bmr@dc.lan:3390"] = "pw" }, "correct horse", When, Fast);
        IReadOnlyDictionary<string, string> back = SessionExchange.Read(text).Secrets!.Decrypt("correct horse");
        Assert.AreEqual("pw", back["rdp:CORP\\bmr@dc.lan:3390"]);
    }

    [TestMethod]
    public void Passwords_round_trip_with_the_passphrase_and_are_not_in_the_clear()
    {
        var passwords = new Dictionary<string, string>
        {
            ["bmr@nas.lan"] = "hunter2-very-secret",
            ["proxy:px@[proxy.lan]:1080"] = "proxy-secret",
        };
        string text = SessionExchange.Write([Full()], passwords, "correct horse", When, Fast);
        Assert.IsFalse(text.Contains("hunter2", StringComparison.Ordinal), "no password in the clear");
        Assert.IsFalse(text.Contains("bmr@nas.lan", StringComparison.Ordinal), "nor which targets have one");

        SessionSecrets secrets = SessionExchange.Read(text).Secrets!;
        IReadOnlyDictionary<string, string> back = secrets.Decrypt("correct horse");
        Assert.AreEqual(2, back.Count);
        Assert.AreEqual("hunter2-very-secret", back["BMR@nas.lan"], "targets compare like Credential Manager, without case");
        Assert.AreEqual("proxy-secret", back["proxy:px@[proxy.lan]:1080"]);
    }

    [TestMethod]
    public void A_wrong_passphrase_throws()
    {
        string text = SessionExchange.Write([Full()], new Dictionary<string, string> { ["a@b"] = "pw" }, "correct horse", When, Fast);
        SessionSecrets secrets = SessionExchange.Read(text).Secrets!;
        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => secrets.Decrypt("wrong horse"));
    }

    [TestMethod]
    [DataRow("data")]
    [DataRow("tag")]
    [DataRow("salt")]
    [DataRow("nonce")]
    public void A_tampered_secret_is_refused(string field)
    {
        string text = SessionExchange.Write([Full()], new Dictionary<string, string> { ["a@b"] = "pw" }, "correct horse", When, Fast);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        JsonObject secrets = root["secrets"]!.AsObject();
        byte[] bytes = Convert.FromBase64String((string)secrets[field]!);
        bytes[0] ^= 1;
        secrets[field] = Convert.ToBase64String(bytes);

        SessionSecrets read = SessionExchange.Read(root.ToJsonString()).Secrets!;
        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => read.Decrypt("correct horse"));

        // A crafted plaintext map — two keys that differ only by case, and a
        // null value — decrypts without a crash: the last of the two names
        // wins and the null is skipped (vetting H-3, F345-8).
        JsonObject crafted = JsonNode.Parse(text)!.AsObject();
        JsonObject craftedSecrets = crafted["secrets"]!.AsObject();
        int iterations = (int)craftedSecrets["iterations"]!;
        byte[] salt = Convert.FromBase64String((string)craftedSecrets["salt"]!);
        byte[] nonce = Convert.FromBase64String((string)craftedSecrets["nonce"]!);
        byte[] key = SessionExchange.DeriveKey("correct horse", salt, iterations);
        string[] craftedJson =
        [
            """{"passwords":{"a@b":"x","A@B":"y"}}""",
            """{"passwords":{"a@b":null}}""",
        ];
        for (int index = 0; index < craftedJson.Length; index++)
        {
            byte[] plain = System.Text.Encoding.UTF8.GetBytes(craftedJson[index]);
            byte[] data = new byte[plain.Length];
            byte[] tag = new byte[16];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, plain, data, tag, SessionExchange.AssociatedData);
            }

            craftedSecrets["data"] = Convert.ToBase64String(data);
            craftedSecrets["tag"] = Convert.ToBase64String(tag);
            SessionSecrets craftedRead = SessionExchange.Read(crafted.ToJsonString()).Secrets!;
            IReadOnlyDictionary<string, string>? decrypted = null;
            Exception? refused = null;
            try
            {
                decrypted = craftedRead.Decrypt("correct horse");
            }
            catch (Exception ex)
            {
                refused = ex;
            }

            Assert.IsNull(refused, $"a crafted map decrypts, not a crash ({refused?.GetType().Name}: {refused?.Message})");
            Assert.IsNotNull(decrypted, "a correctly encrypted crafted map decrypts");
            if (index == 0)
            {
                Assert.AreEqual(1, decrypted.Count, "two names that differ only by case are one entry");
                Assert.AreEqual("y", decrypted["a@b"], "the last of two same-named passwords wins, under either case");
            }
            else
            {
                Assert.IsEmpty(decrypted, "a null value is skipped");
            }
        }
    }

    [TestMethod]
    public void Changing_the_iteration_count_is_refused_or_detected()
    {
        string text = SessionExchange.Write([Full()], new Dictionary<string, string> { ["a@b"] = "pw" }, "correct horse", When, Fast);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        root["secrets"]!["iterations"] = 1;
        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(root.ToJsonString()), "too weak to trust");
        root["secrets"]!["iterations"] = int.MaxValue;
        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(root.ToJsonString()), "a stall");
        root["secrets"]!["iterations"] = Fast + 1;
        SessionSecrets read = SessionExchange.Read(root.ToJsonString()).Secrets!;
        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => read.Decrypt("correct horse"));
    }

    [TestMethod]
    public void An_iteration_count_over_the_ceiling_is_refused_before_deriving()
    {
        // Write at Fast and edit the number: deriving a real 10-million-round
        // key only to refuse it was seconds of CPU per run (vetting M-19).
        string text = SessionExchange.Write([Full()], new Dictionary<string, string> { ["a@b"] = "pw" }, "correct horse", When, Fast);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        JsonObject secrets = root["secrets"]!.AsObject();
        secrets["iterations"] = 10_000_000;

        // "Before deriving", against a measured Fast derivation: a 10-million
        // round key would be a hundred of those, so a refusal far below ten is
        // not deriving (vetting M-19).
        byte[] salt = Convert.FromBase64String((string)secrets["salt"]!);
        var fastWatch = System.Diagnostics.Stopwatch.StartNew();
        _ = SessionExchange.DeriveKey("correct horse", salt, Fast);
        fastWatch.Stop();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(root.ToJsonString()));
        watch.Stop();
        Assert.IsTrue(
            watch.ElapsedMilliseconds < Math.Max(100, fastWatch.ElapsedMilliseconds * 10),
            $"refusing took {watch.ElapsedMilliseconds} ms; a Fast derivation took {fastWatch.ElapsedMilliseconds} ms");
    }

    [TestMethod]
    public void The_ceiling_itself_still_decrypts()
    {
        string text = SessionExchange.Write(
            [Full()], new Dictionary<string, string> { ["a@b"] = "pw" }, "correct horse", When, SessionExchange.MaxIterations);
        SessionSecrets secrets = SessionExchange.Read(text).Secrets!;
        Assert.AreEqual("pw", secrets.Decrypt("correct horse")["a@b"]);
    }

    [TestMethod]
    public void A_short_passphrase_is_refused_on_export()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            SessionExchange.Write([Full()], new Dictionary<string, string>(), "short", When, Fast));
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("""{"format":"something-else","version":1,"sessions":[]}""")]
    [DataRow("""{"format":"shh-sessions","version":3,"sessions":[]}""")]
    [DataRow("""{"format":"shh-sessions","version":1}""")]
    [DataRow("""{"version":2,"sessions":[]}""")]
    public void Other_files_are_refused(string text)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(text));
    }

    [TestMethod]
    public void More_than_100_sessions_are_refused()
    {
        IReadOnlyList<SavedSession> many = Enumerable.Range(0, 2001).Select(i => Full() with { Name = $"s{i}" }).ToList();
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(
            () => SessionExchange.Read(SessionExchange.Write(many, null, null, When)));
        StringAssert.Contains(error.Message, "more than 2,000 sessions");
    }

    [TestMethod]
    public void An_invalid_session_is_planned_as_a_refused_row()
    {
        string text = SessionExchange.Write([Full()], null, null, When);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        root["sessions"]![0]!["host"] = "bad host";
        SessionExchangeFile file = SessionExchange.Read(root.ToJsonString());
        PlannedImport row = SessionImport.Plan([], file.Candidates).Single();
        Assert.IsFalse(row.CanSelect);
        StringAssert.StartsWith(row.Notes[0], "host must be");
    }

    [TestMethod]
    public void A_null_session_in_an_export_is_invalid_data()
    {
        const string text = """{"format":"shh-sessions","version":2,"sessions":[null]}""";

        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(text));
    }

    [TestMethod]
    public void The_written_file_is_complete_and_leaves_no_temp_file()
    {
        string directory = Path.Combine(Path.GetTempPath(), "shh-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "out.json");
            SessionExchange.WriteFile(path, SessionExchange.Write([Full()], null, null, When));
            Assert.AreEqual(1, SessionExchange.ReadFile(path).Candidates.Count);
            Assert.AreEqual("out.json", string.Join(",", Directory.GetFiles(directory).Select(Path.GetFileName)));
            using JsonDocument _ = JsonDocument.Parse(File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
