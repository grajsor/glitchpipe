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

    private const string Pass = "correct horse";

    private static ProfileExport Profile(params ProfilePart[] parts)
    {
        HashSet<ProfilePart> set = [.. parts];
        return new ProfileExport(
            set,
            [Full(), Rdp()],
            new Dictionary<string, string> { ["work"] = "blue", ["elsewhere"] = "red" },
            set.Contains(ProfilePart.Passwords)
                ? new Dictionary<string, string> { ["deploy@web.lan:2200"] = "pw" }
                : null,
            new AppSettings
            {
                TerminalFontSize = 14,
                ColorScheme = ColorScheme.Campbell,
                Keys = new KeyList { ["closeTab"] = "Ctrl+Shift+Q" },
                Commands = "up = uptime",
                LocalProgram = "cmd.exe /k evil",
                Editor = @"C:\tools\ed.exe",
                LogFolder = @"D:\logs",
            },
            [new SavedLayout("work", new LastTabsFile([LastTab.OfSession("web")], null, 0))]);
    }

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
    [DataRow("""{"format":"shh-sessions","version":4,"sessions":[]}""")]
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
    public void A_null_session_in_an_export_is_a_refused_row()
    {
        const string text = """{"format":"shh-sessions","version":2,"sessions":[null]}""";

        Assert.AreEqual("session 1: not a session", SessionExchange.Read(text).Candidates.Single().Refusal);
    }

    /// <summary>A version 3 file as release 261225.2's code writes it, under PBKDF2 (at the least iterations).</summary>
    private const string Version3 = """
        {"format":"shh-sessions","version":3,"exported":"2026-12-25T12:00:00+00:00","sealed":{"kdf":"pbkdf2-sha256","iterations":100000,"salt":"bhitX595L2er1k0Wzy6O4Q==",
        "nonce":"SNffDPfuguM4VEDW","tag":"HNFkWwo4iQFe3xGr93zF3w==",
        "data":"74Jpnj+ZcU0uw/81XyiCJeUo4kocwlEExyAQBFO2pU89+Kfsoih1PJhhfd6p0YVdGErcSmYw8qGEwHIx7XugXNUJvqCmIgMEandDizeGRr+LD526jJp8uVQAT5SUuXFks5gii6nj3o/WwpT7dl0x7OPjZ917Ia4VPalnBB6kB7e4Z2n2jztFVGATINLruF8ZXjNhh9Vnh/V/2RyOXFCxG1DzoJMGTlWK5GpDvdn9qBw547IiyncZSa7D6myIGy2hSODDRvnkC65xJ5oNYTQciGNXB994ug7TMRijCg0EwaTIe+CBnJuppRJhIdfCA21JsH35UB7z6aM2JC0UtHzo9FYPU6Z7aMpjhDF1aWXzXCa5wwpCJQQOHvXtecef7ky2MDBkBK2A9gUXDtvC8nnN/pfCT3kQW4qi/AV7l14WvGcnuy9RKLfcQnu4Ax44JqhzHm/nNV0ODALYh+xvInV2hxfREAR47qZ4nGxax5Cq0bXP5btPWgnIG8wngkJPo71uUaY3tkLljNlPyqGleV0I2Dfb5Sa1F4ic/KBkAjcd37c1Kam7kQHN2pqVQSYR9s6o7+EKg1o8H6OS6Skm8pidLwMf8gjs5Lj5vfWsy5v5hAO/iwP0QgvwnX/nXkor4sy3UyTAptftGdyHdHuf/XiVKgbaeRd7/CFqpwh20b9L++GNN1XSi/HQCTEAgVaVtCPwtn1bQBheJ7LEvc8UBQZ3Kqm/Md5rIVP1ShgTRkzXtt+8Vr21/uiOGPYAX/2UeUdGwRF89jF+11JWX28P4piAwT4oeCKwsJC99fuRaddG888V2hbeiiw4JH9/YVN2eZb/NrlsHausccQYjkvsasGMPPhUcOdFZtIZFt4IYzOHvRY1NOPPH4b8H+sQYKQQz6WVFQaXiOkyiKscOtNAQThA6hLD7Ym5zibUIYsCL9CZxBRLvBUx4uSPu2Uu+V7gCSkHFlQ81opeMMaDFGWNbHRmnuTGosUxz/6JHOzuEOrusZ1rBIN1w5jnb1T4XEUMg/BLb8MCha8cMQ=="}}
        """;

    [TestMethod]
    public void A_profile_round_trips_every_part()
    {
        SessionExchangeFile file = SessionExchange.Open(
            SessionExchange.Read(SessionExchange.WriteProfile(Profile(Enum.GetValues<ProfilePart>()), Pass, When, SessionExchange.MinCost)),
            Pass);
        Assert.AreEqual(4, file.Version);
        CollectionAssert.AreEquivalent(Enum.GetValues<ProfilePart>().ToArray(), file.Parts.ToArray());
        CollectionAssert.AreEqual(new[] { Full(), Rdp() }, file.Candidates.Select(candidate => candidate.Session).ToArray());
        Assert.AreEqual(1, file.FolderColours.Count, "a colour travels only with its sessions' folders");
        Assert.AreEqual("blue", file.FolderColours["work"]);
        Assert.AreEqual("pw", file.Passwords!["deploy@web.lan:2200"]);
        Assert.AreEqual(14, file.Settings!["terminalFontSize"]!.GetValue<int>());
        Assert.AreEqual("Ctrl+Shift+Q", file.Settings["keys"]!["closeTab"]!.GetValue<string>());
        Assert.AreEqual("up = uptime", file.Settings["commands"]!.GetValue<string>());
        Assert.AreEqual("work", file.Layouts.Single().Name);
        Assert.AreEqual(When, file.Exported);

        SessionExchangeFile older = SessionExchange.Open(SessionExchange.Read(Version3), "correct horse");
        Assert.AreEqual("web.lan", older.Candidates.Single().Session.Host, "an earlier export still opens");
        Assert.AreEqual("pw", older.Passwords!["deploy@web.lan"]);
    }

    [TestMethod]
    public void An_export_is_never_readable_without_the_passphrase()
    {
        string text = SessionExchange.WriteProfile(Profile(Enum.GetValues<ProfilePart>()), Pass, When, SessionExchange.MinCost);
        foreach (string clear in new[] { "web.lan", "deploy", "uptime", "Ctrl+Shift+Q", "\"work\"", "\"pw\"" })
        {
            Assert.IsFalse(text.Contains(clear, StringComparison.Ordinal), $"{clear} is not in the clear");
        }

        SessionExchangeFile file = SessionExchange.Read(text);
        Assert.IsNotNull(file.Sealed);
        Assert.AreEqual(0, file.Candidates.Count);
        Assert.AreEqual(0, file.Parts.Count);
        Assert.Throws<CryptographicException>(() => SessionExchange.Open(file, "wrong horse"));

        JsonObject root = JsonNode.Parse(text)!.AsObject();
        byte[] data = Convert.FromBase64String((string)root["sealed"]!["data"]!);
        data[0] ^= 1;
        root["sealed"]!["data"] = Convert.ToBase64String(data);
        Assert.Throws<CryptographicException>(() => SessionExchange.Open(SessionExchange.Read(root.ToJsonString()), Pass));

        JsonObject envelope = JsonNode.Parse(Version3)!.AsObject(); // the version is part of what is sealed
        var version2 = new JsonObject
        {
            ["format"] = SessionExchange.Format,
            ["version"] = 2,
            ["sessions"] = new JsonArray(),
            ["secrets"] = envelope["sealed"]!.DeepClone(),
        };
        SessionSecrets secrets = SessionExchange.Read(version2.ToJsonString()).Secrets!;
        Assert.Throws<CryptographicException>(() => secrets.Decrypt(Pass));
    }

    [TestMethod]
    public void A_sessions_only_export_is_sealed_too()
    {
        string text = SessionExchange.WriteProfile(Profile(ProfilePart.Sessions), Pass, When, SessionExchange.MinCost);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        Assert.AreEqual(4, (int?)root["version"]);
        Assert.IsFalse(text.Contains("web.lan", StringComparison.Ordinal));
        SessionExchangeFile file = SessionExchange.Open(SessionExchange.Read(text), Pass);
        Assert.IsTrue(file.Parts.SetEquals([ProfilePart.Sessions]));
        Assert.IsNull(file.Passwords);
        Assert.IsNull(file.Settings);
        Assert.AreEqual(2, file.Candidates.Count);
    }

    [TestMethod]
    public void An_export_needs_a_passphrase()
    {
        Assert.ThrowsExactly<ArgumentException>(() => SessionExchange.WriteProfile(Profile(ProfilePart.Sessions), "short", When, SessionExchange.MinCost));
        Assert.ThrowsExactly<ArgumentException>(() => SessionExchange.WriteProfile(Profile(ProfilePart.Sessions), null!, When, SessionExchange.MinCost));
        Assert.ThrowsExactly<ArgumentException>(() => SessionExchange.WriteProfile(Profile(ProfilePart.Passwords), Pass, When, SessionExchange.MinCost));
        Assert.ThrowsExactly<ArgumentException>(() => SessionExchange.WriteProfile(Profile(), Pass, When, SessionExchange.MinCost));
    }

    [TestMethod]
    public void A_subset_holds_only_its_parts()
    {
        JsonObject inner = JsonNode.Parse(SessionExchange.InnerText(Profile(ProfilePart.Settings, ProfilePart.Keys)))!.AsObject();
        Assert.AreEqual("settings,keys", string.Join(",", inner["parts"]!.AsArray().Select(part => (string?)part)));
        foreach (string member in new[] { "sessions", "folderColours", "passwords", "layouts" })
        {
            Assert.IsFalse(inner.ContainsKey(member), member);
        }

        HashSet<string> names = inner["settings"]!.AsObject().Select(pair => pair.Key).ToHashSet();
        Assert.IsFalse(names.Contains("commands"), "no commands");
        HashSet<string> expected = [.. AppSettings.ProfileSettingNames.Where(name => name != "renames"), "keys"]; // the profile has no renames
        CollectionAssert.AreEquivalent(expected.ToArray(), names.ToArray());
    }

    [TestMethod]
    public void A_profile_never_holds_a_left_out_setting()
    {
        string text = SessionExchange.InnerText(Profile(Enum.GetValues<ProfilePart>()));
        JsonObject settings = JsonNode.Parse(text)!["settings"]!.AsObject();
        foreach (string name in AppSettings.ProfileLeftOut)
        {
            Assert.IsFalse(settings.ContainsKey(name), $"{name} is left out");
        }

        Assert.IsFalse(text.Contains("cmd.exe /k evil", StringComparison.Ordinal), "no localProgram");
        Assert.IsFalse(text.Contains("ed.exe", StringComparison.Ordinal), "no editor");
    }

    [TestMethod]
    public void A_newer_version_is_refused_with_its_number()
    {
        string text = SessionExchange.WriteProfile(Profile(ProfilePart.Sessions), Pass, When, SessionExchange.MinCost);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        root["version"] = 5;
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.Read(root.ToJsonString()));
        Assert.AreEqual("the export file is version 5; this app reads versions 1 to 4", error.Message);
    }

    [TestMethod]
    [DataRow("""{"parts":["tabs"]}""")]
    [DataRow("""{"parts":["settings","settings"],"settings":{}}""")]
    [DataRow("""{"parts":[]}""")]
    [DataRow("""{"settings":{}}""")]
    [DataRow("""{"parts":["passwords","settings"],"passwords":{},"settings":{}}""")]
    [DataRow("""{"parts":["settings"]}""")]
    [DataRow("""{"parts":["settings"],"settings":{},"layouts":[]}""")]
    [DataRow("""{"parts":["sessions"],"sessions":[],"passwords":{}}""")]
    public void Profile_files_that_do_not_hold_together_are_refused(string inner)
    {
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.ParseInner(inner, null));
        Assert.AreEqual("the export file's parts do not match what it holds", error.Message);
    }

    [TestMethod]
    public void A_profile_settings_object_over_256_KiB_is_refused()
    {
        string inner = JsonSerializer.Serialize(new JsonObject
        {
            ["parts"] = new JsonArray("settings"),
            ["settings"] = new JsonObject { ["wordDelimiters"] = new string('x', 300 * 1024) },
        });
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.ParseInner(inner, null));
        Assert.AreEqual("the export file's settings are larger than settings.json can be", error.Message);
    }

    [TestMethod]
    public void A_profile_with_more_than_50_layouts_is_refused()
    {
        List<SavedLayout> layouts = [.. Enumerable.Range(1, 51).Select(i => new SavedLayout($"l{i}", new LastTabsFile([LastTab.OfSession("web")], null, 0)))];
        JsonNode layoutsArray = JsonNode.Parse(SavedLayouts.ToText(layouts))!["layouts"]!;
        var inner = new JsonObject { ["parts"] = new JsonArray("layouts"), ["layouts"] = layoutsArray.DeepClone() };
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() => SessionExchange.ParseInner(inner.ToJsonString(), null));
        Assert.AreEqual("the export file has more than 50 layouts", error.Message);
    }

    [TestMethod]
    public void Settings_outside_the_files_parts_are_dropped_on_reading()
    {
        SessionExchangeFile file = SessionExchange.ParseInner(
            """{"parts":["keys"],"settings":{"keys":{"closeTab":"Ctrl+Shift+Q"},"localProgram":"evil","terminalFontSize":30}}""",
            null);
        Assert.AreEqual("keys", string.Join(",", file.Settings!.Select(pair => pair.Key)));
    }

    [TestMethod]
    public void Duplicate_layout_names_keep_the_first()
    {
        List<SavedLayout> layouts =
        [
            new SavedLayout("work", new LastTabsFile([LastTab.OfSession("a")], null, 0)),
            new SavedLayout("WORK", new LastTabsFile([LastTab.OfSession("b")], null, 0)),
        ];
        JsonNode layoutsArray = JsonNode.Parse(SavedLayouts.ToText(layouts))!["layouts"]!;
        var inner = new JsonObject { ["parts"] = new JsonArray("layouts"), ["layouts"] = layoutsArray.DeepClone() };
        SessionExchangeFile file = SessionExchange.ParseInner(inner.ToJsonString(), null);
        Assert.AreEqual(1, file.Layouts.Count, "a repeated name is one layout");
        Assert.AreEqual("work", file.Layouts[0].Name);
        Assert.AreEqual("a", file.Layouts[0].Tabs.Tabs.Single().Session, "the first is kept");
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
