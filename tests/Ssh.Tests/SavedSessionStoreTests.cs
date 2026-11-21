using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SavedSessionStoreTests
{
    private static readonly string[] SessionProperties =
        ["name", "folder", "host", "port", "user", "auth", "keyPath", "terminal", "startup"];

    [TestMethod]
    public void Startup_is_saved_and_missing_means_false()
    {
        string path = Path.Combine(Path.GetTempPath(), "ssh-startup-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                { "version": 2, "sessions": [
                  { "name": "old", "folder": "", "host": "old.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" } ] }
                """);
            var store = new SavedSessionStore(path);
            SavedSession old = store.Load().Sessions.Single();
            Assert.IsFalse(old.Startup, "a file without the field");

            store.Save([old with { Startup = true }]);
            StringAssert.Contains(File.ReadAllText(path), "\"startup\": true");
            Assert.IsTrue(new SavedSessionStore(path).Load().Sessions.Single().Startup);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private string _directory = string.Empty;
    private string _path = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-sessions-" + Guid.NewGuid().ToString("N"));
        _path = Path.Combine(_directory, "sessions.json");
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static SavedSession Session(
        string name = "nas",
        string folder = "",
        string host = "nas.lan",
        int port = 22,
        string user = "bmr",
        SavedSessionAuth auth = SavedSessionAuth.Key,
        string keyPath = "~/.ssh/id_ed25519",
        string terminal = TerminalTypes.Default) => new()
    {
        Name = name,
        Folder = folder,
        Host = host,
        Port = port,
        User = user,
        Auth = auth,
        KeyPath = keyPath,
        Terminal = terminal,
    };

    private void Write(string json) => File.WriteAllText(_path, json);

    private SavedSessionStore Store => new(_path);

    [TestMethod]
    public void Filter_matches_words_in_any_field()
    {
        SavedSession session = Session(name: "Nasty Server", folder: "Home Lab", host: "nas.lan", user: "bmr");

        Assert.IsTrue(SavedSession.MatchesFilter(session, string.Empty));
        Assert.IsTrue(SavedSession.MatchesFilter(session, "  nas  "));
        Assert.IsTrue(SavedSession.MatchesFilter(session, "LAB"));
        Assert.IsTrue(SavedSession.MatchesFilter(session, "home bmr"));
        Assert.IsTrue(SavedSession.MatchesFilter(session, "NASTY nas"));
        Assert.IsFalse(SavedSession.MatchesFilter(session, "home work"));
        Assert.IsFalse(SavedSession.MatchesFilter(session, "missing"));
    }

    [TestMethod]
    public void Missing_file_is_an_empty_list()
    {
        SavedSessionLoadResult result = Store.Load();

        Assert.IsNull(result.Error);
        Assert.AreEqual(0, result.Sessions.Count);
        Assert.IsFalse(result.FileExists);
    }

    [TestMethod]
    public void Version_2_round_trips_every_field()
    {
        var store = Store;
        SavedSession[] sessions =
        [
            Session(folder: "home", terminal: TerminalTypes.Direct),
            Session(
                name: "pi",
                host: "pi",
                port: 2200,
                user: "root",
                auth: SavedSessionAuth.Password,
                keyPath: "",
                terminal: TerminalTypes.Xterm),
        ];

        store.Save(sessions);
        SavedSessionLoadResult loaded = store.Load();

        Assert.IsNull(loaded.Error);
        Assert.AreEqual(2, loaded.Version);
        CollectionAssert.AreEqual(sessions, loaded.Sessions.ToArray());
        Assert.AreEqual("bmr@nas.lan", loaded.Sessions[0].Target);
        Assert.AreEqual("root@pi:2200", loaded.Sessions[1].Target);

        string json = File.ReadAllText(_path);
        Assert.IsFalse(json.Contains("passphrase", StringComparison.OrdinalIgnoreCase), json);
        Assert.IsFalse(File.Exists(_path + ".tmp"));

        using JsonDocument document = JsonDocument.Parse(json);
        string[] propertyNames = document.RootElement
            .GetProperty("sessions")[0]
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();
        CollectionAssert.AreEquivalent(SessionProperties, propertyNames);
    }

    [TestMethod]
    public void Ipv6_host_is_stored_without_brackets_and_target_adds_them()
    {
        var store = Store;
        SavedSession session = Session(host: "fe80::1", port: 2200);
        store.Save([session]);

        SavedSession loaded = store.Load().Sessions.Single();

        Assert.AreEqual("fe80::1", loaded.Host);
        Assert.AreEqual("bmr@[fe80::1]:2200", loaded.Target);
        Assert.IsFalse(File.ReadAllText(_path).Contains("[fe80::1]", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Folders_ignore_case_and_keep_the_first_spelling()
    {
        var store = Store;
        store.Save(
        [
            Session(name: "one", folder: "Home"),
            Session(name: "two", folder: "home"),
        ]);

        SavedSessionLoadResult loaded = store.Load();

        Assert.IsNull(loaded.Error);
        Assert.AreEqual("Home", loaded.Sessions[0].Folder);
        Assert.AreEqual("Home", loaded.Sessions[1].Folder);
    }

    [TestMethod]
    public void Field_limits_and_rules_are_enforced()
    {
        Assert.IsTrue(SavedSession.TryValidate(Session(), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(name: ""), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(name: new string('n', 61)), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(name: new string('n', 60)), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(name: "bad\nname"), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(folder: new string('f', 41)), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(folder: new string('f', 40)), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(host: ""), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(host: new string('h', 254)), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(host: new string('h', 253)), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(host: "bad host"), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(host: "nas@lan"), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(port: 0), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(port: 65536), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(port: 1), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(port: 65535), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(user: ""), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(user: new string('u', 65)), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(user: new string('u', 64)), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(user: "a b"), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(user: "a@b"), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(user: "a:b"), out _));

        Assert.IsTrue(SavedSession.TryValidate(Session(keyPath: ""), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(keyPath: new string('k', 1024)), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(keyPath: new string('k', 1025)), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(keyPath: "bad\nkey"), out _));
        Assert.IsFalse(SavedSession.TryValidate(
            Session(auth: SavedSessionAuth.Password, keyPath: "~/.ssh/id_ed25519"), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(terminal: "vt100"), out _));
        Assert.IsFalse(SavedSession.TryValidate(Session(terminal: ""), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(terminal: TerminalTypes.Xterm), out _));
    }

    [TestMethod]
    public void Duplicate_names_are_refused_case_insensitively()
    {
        SavedSession one = Session(name: "nas");
        SavedSession two = one with { Name = "NAS" };

        Assert.ThrowsExactly<InvalidOperationException>(() => Store.Save([one, two]));
    }

    [TestMethod]
    public void Version_1_is_read_without_writing_and_backed_up_on_first_save()
    {
        const string version1 = """
            {
              "version": 1,
              "sessions": [
                { "name": "nas", "target": "bmr@nas:22", "auth": "key", "keyPath": "~/.ssh/id_ed25519" },
                { "name": "pi", "target": "root@pi:2200", "auth": "password", "keyPath": "" }
              ]
            }
            """;
        Write(version1);
        var store = Store;
        SavedSessionLoadResult loaded = store.Load();

        Assert.IsNull(loaded.Error);
        Assert.AreEqual(1, loaded.Version);
        Assert.AreEqual(2, loaded.Sessions.Count);
        Assert.AreEqual("nas", loaded.Sessions[0].Host);
        Assert.AreEqual(22, loaded.Sessions[0].Port);
        Assert.AreEqual("root@pi:2200", loaded.Sessions[1].Target);
        Assert.AreEqual(TerminalTypes.Default, loaded.Sessions[0].Terminal);
        Assert.AreEqual(version1, File.ReadAllText(_path));

        store.Save(loaded.Sessions);
        Assert.AreEqual(version1, File.ReadAllText(store.BackupPath));
        Assert.IsTrue(File.ReadAllText(_path).Contains("\"version\": 2", StringComparison.Ordinal));

        string backup = File.ReadAllText(store.BackupPath);
        store.Save([loaded.Sessions[0]]);
        Assert.AreEqual(backup, File.ReadAllText(store.BackupPath));
    }

    [TestMethod]
    public void Version_2_with_unknown_terminal_is_refused_and_left_alone()
    {
        const string version2 = """
            { "version": 2, "sessions": [
              { "name": "nas", "folder": "", "host": "nas", "port": 22, "user": "bmr",
                "auth": "key", "keyPath": "", "terminal": "vt100" } ] }
            """;
        Write(version2);

        SavedSessionLoadResult loaded = Store.Load();

        Assert.IsNotNull(loaded.Error);
        StringAssert.Contains(loaded.Error, "terminal");
        Assert.AreEqual(version2, File.ReadAllText(_path));
    }

    [TestMethod]
    public void Unknown_version_is_refused()
    {
        Write("""{"version":99,"sessions":[]}""");

        SavedSessionLoadResult result = Store.Load();

        Assert.IsNotNull(result.Error);
        StringAssert.Contains(result.Error, "unsupported version");
    }

    [TestMethod]
    public void Outside_change_refuses_the_write_until_reload()
    {
        var store = Store;
        store.Save([Session()]);
        SavedSessionLoadResult loaded = store.Load();
        File.WriteAllText(_path, File.ReadAllText(_path) + "\n");

        InvalidOperationException change = Assert.ThrowsExactly<InvalidOperationException>(
            () => store.Save(loaded.Sessions));
        StringAssert.Contains(change.Message, "changed outside this window");

        store.Load();
        store.Save(loaded.Sessions);
    }

    [TestMethod]
    public void Rename_folder_writes_once_and_merges_into_existing_spelling()
    {
        var store = Store;
        store.Save(
        [
            Session(name: "one", folder: "home"),
            Session(name: "two", folder: "Home"),
            Session(name: "three", folder: "work"),
            Session(name: "four", folder: ""),
        ]);
        SavedSessionLoadResult loaded = store.Load();
        Assert.IsNull(loaded.Error);
        IReadOnlyList<SavedSession> renamed = store.RenameFolder(loaded.Sessions, "home", "WORK");

        Assert.AreEqual(3, renamed.Count(session => session.Folder == "work"));
        Assert.AreEqual("work", renamed.Single(session => session.Name == "one").Folder);
        Assert.AreEqual("work", renamed.Single(session => session.Name == "two").Folder);
        SavedSessionLoadResult after = store.Load();
        Assert.IsNull(after.Error);
        Assert.AreEqual(3, after.Sessions.Count(session => session.Folder == "work"));
        Assert.AreEqual(1, after.Sessions.Count(session => session.Folder.Length == 0));
    }

    [TestMethod]
    public void Save_is_atomic_and_writes_version_2()
    {
        var store = Store;
        store.Save([Session()]);

        Assert.IsTrue(File.Exists(_path));
        Assert.IsFalse(File.Exists(_path + ".tmp"));
        Assert.IsTrue(File.ReadAllText(_path).Contains("\"version\": 2", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Serialized_file_has_no_secret_fields()
    {
        var store = Store;
        store.Save([Session()]);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_path));
        string[] propertyNames = document.RootElement
            .GetProperty("sessions")[0]
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();

        CollectionAssert.AreEquivalent(SessionProperties, propertyNames);
    }
}
