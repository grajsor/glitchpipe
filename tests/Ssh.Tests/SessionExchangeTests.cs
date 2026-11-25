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

    [TestMethod]
    public void Every_field_round_trips()
    {
        SavedSession session = Full();
        SessionExchangeFile file = SessionExchange.Read(SessionExchange.Write([session], null, null, When));
        Assert.AreEqual(session, file.Candidates.Single().Session);
        Assert.IsNull(file.Candidates.Single().Refusal);
        Assert.IsNull(file.Secrets);
        Assert.AreEqual(When, file.Exported);
    }

    [TestMethod]
    public void Without_passwords_the_file_has_no_secrets_block()
    {
        string text = SessionExchange.Write([Full()], null, null, When);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        Assert.AreEqual("shh-sessions", (string?)root["format"]);
        Assert.AreEqual(1, (int?)root["version"]);
        Assert.IsFalse(root.ContainsKey("secrets"));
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
    public void A_short_passphrase_is_refused_on_export()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            SessionExchange.Write([Full()], new Dictionary<string, string>(), "short", When, Fast));
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("""{"format":"something-else","version":1,"sessions":[]}""")]
    [DataRow("""{"format":"shh-sessions","version":2,"sessions":[]}""")]
    [DataRow("""{"format":"shh-sessions","version":1}""")]
    [DataRow("""{"version":2,"sessions":[]}""")]
    public void Other_files_are_refused(string text)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(text));
    }

    [TestMethod]
    public void More_than_100_sessions_are_refused()
    {
        IReadOnlyList<SavedSession> many = Enumerable.Range(0, 101).Select(i => Full() with { Name = $"s{i}" }).ToList();
        Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(SessionExchange.Write(many, null, null, When)));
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
