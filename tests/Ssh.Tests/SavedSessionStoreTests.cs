using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SavedSessionStoreTests
{
    private static readonly string[] SessionProperties =
        ["name", "folder", "host", "port", "user", "auth", "keyPath", "terminal", "startup", "askUser", "font", "fontSize", "keepAlive", "compression", "environment", "loginCommands", "forwards", "proxy", "jump", "wakeMac", "wakeWait", "forwardAgent", "x11", "delegateKerberos", "protocol", "log", "colour", "commands"];

    [TestMethod]
    public void Startup_active_is_one_startup_session()
    {
        string path = Path.Combine(_directory, "ssh-active-" + Guid.NewGuid().ToString("N") + ".json");
        SavedSession a = Session("a", host: "a.lan") with { Startup = true, StartupOrder = 2, StartupActive = true };
        SavedSession b = Session("b", host: "b.lan") with { Startup = true, StartupOrder = 1, StartupActive = true };
        SavedSession c = Session("c", host: "c.lan") with { StartupActive = true }; // a Duplicate's copy: startup off, mark kept
        new SavedSessionStore(path).Save([a, b, c]);
        IReadOnlyList<SavedSession> back = new SavedSessionStore(path).Load().Sessions;
        Assert.AreEqual("b", string.Join(", ", back.Where(s => s.StartupActive).Select(s => s.Name)),
            "the first in startup order keeps the mark; a session not at startup never has it");
        Assert.AreEqual(1, File.ReadAllText(path).Split("\"startupActive\"").Length - 1, "the file has one mark");

        File.WriteAllText(path, """
            { "version": 5, "sessions": [
              { "name": "a", "host": "a.lan", "startup": true, "startupOrder": 2, "startupActive": true },
              { "name": "b", "host": "b.lan", "startup": true, "startupOrder": 1, "startupActive": true } ] }
            """);
        Assert.AreEqual("b", string.Join(", ", new SavedSessionStore(path).Load().Sessions.Where(s => s.StartupActive).Select(s => s.Name)),
            "a hand-edited file reads with one mark, the one the start already used");
    }

    [TestMethod]
    public void Startup_is_saved_and_missing_means_false()
    {
        string path = Path.Combine(_directory, "ssh-startup-" + Guid.NewGuid().ToString("N") + ".json");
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

            // The startup order: a place per session, 0 = no place.
            var x = Session("x", folder: "b", host: "x.lan") with { Startup = true };
            var y = Session("y", host: "y.lan") with { Startup = true };
            var z = Session("z", folder: "a", host: "z.lan") with { Startup = true };
            var w = Session("w", host: "w.lan");
            SavedSession[] all = [x, y, z, w];

            Assert.AreEqual(
                "y, z, x",
                string.Join(", ", SavedSessionStore.InStartupOrder(all).Select(session => session.Name)),
                "no place: today's order, no folder first, then folder and name");
            store.Save(all);
            Assert.IsFalse(
                File.ReadAllText(path).Contains("startupOrder", StringComparison.Ordinal),
                "a file without places has no startupOrder");

            IReadOnlyList<SavedSession> ordered = SavedSessionStore.WithStartupOrder(all, ["x", "y", "gone"], null);
            Assert.AreEqual(1, ordered.Single(session => session.Name == "x").StartupOrder);
            Assert.AreEqual(2, ordered.Single(session => session.Name == "y").StartupOrder);
            Assert.IsFalse(ordered.Single(session => session.Name == "z").Startup, "a session left out is not startup");
            Assert.AreEqual(0, ordered.Single(session => session.Name == "z").StartupOrder);
            Assert.IsFalse(ordered.Single(session => session.Name == "w").Startup);
            Assert.AreEqual(
                "x, y",
                string.Join(", ", SavedSessionStore.InStartupOrder(ordered).Select(session => session.Name)));
            store.Save(ordered);
            string written = File.ReadAllText(path);
            StringAssert.Contains(written, "\"startupOrder\": 1");
            StringAssert.Contains(written, "\"startupOrder\": 2");
            IReadOnlyList<SavedSession> back = new SavedSessionStore(path).Load().Sessions;
            Assert.AreEqual(
                "x, y, z, w",
                string.Join(", ", back.Select(session => session.Name)),
                "the file's order is unchanged");
            Assert.AreEqual(
                "x, y",
                string.Join(", ", SavedSessionStore.InStartupOrder(back).Select(session => session.Name)),
                "the order survives a save and a load");

            // Mixed: a place, no place, a place.
            SavedSession[] mixed =
            [
                x with { StartupOrder = 1 },
                y with { StartupOrder = 0 },
                z with { Startup = true, StartupOrder = 0 },
            ];
            Assert.AreEqual(
                "x, y, z",
                string.Join(", ", SavedSessionStore.InStartupOrder(mixed).Select(session => session.Name)));

            // The form's checkbox: a save keeps an old file's order, a ticked
            // session joins the end, a placed one keeps its place.
            (IReadOnlyList<SavedSession> kept, int keptOrder) = SavedSessionStore.StartupForForm(all, "z", true);
            Assert.AreEqual(0, keptOrder, "a form save keeps an old file's order");
            SavedSession[] afterKept = [.. kept.Select(session => session.Name == "z" ? session with { StartupOrder = keptOrder } : session)];
            Assert.AreEqual(
                "y, z, x",
                string.Join(", ", SavedSessionStore.InStartupOrder(afterKept).Select(session => session.Name)));

            (IReadOnlyList<SavedSession> ticked, int tickedOrder) = SavedSessionStore.StartupForForm(all, "w", true);
            Assert.AreEqual(4, tickedOrder, "a newly ticked session joins the end");
            Assert.AreEqual(1, ticked.Single(session => session.Name == "y").StartupOrder);
            Assert.AreEqual(2, ticked.Single(session => session.Name == "z").StartupOrder);
            Assert.AreEqual(3, ticked.Single(session => session.Name == "x").StartupOrder);
            SavedSession[] afterTicked = [.. ticked.Select(session => session.Name == "w" ? session with { Startup = true, StartupOrder = tickedOrder } : session)];
            Assert.AreEqual(
                "y, z, x, w",
                string.Join(", ", SavedSessionStore.InStartupOrder(afterTicked).Select(session => session.Name)));

            // Mixed: a place and no places.
            SavedSession[] partially = [x with { StartupOrder = 1 }, y, z];
            (IReadOnlyList<SavedSession> numbered, int numberedOrder) = SavedSessionStore.StartupForForm(partially, "w", true);
            Assert.AreEqual(1, numbered.Single(session => session.Name == "x").StartupOrder, "a place is kept");
            Assert.AreEqual(2, numbered.Single(session => session.Name == "y").StartupOrder, "no place is numbered in order");
            Assert.AreEqual(3, numbered.Single(session => session.Name == "z").StartupOrder);
            Assert.AreEqual(4, numberedOrder);

            // A numbered list: the same place, 0 when off, the end for a new one.
            Assert.AreEqual(1, SavedSessionStore.StartupForForm(ordered, "x", true).Order, "a place is kept on a rename");
            Assert.AreEqual(0, SavedSessionStore.StartupForForm(ordered, "x", false).Order, "unchecked has no place");
            Assert.AreEqual(3, SavedSessionStore.StartupForForm(ordered, null, true).Order, "a new session joins the end");

            // A bad value reads as no place and the rest of the file is kept.
            File.WriteAllText(path, """
                { "version": 5, "sessions": [
                  { "name": "bad", "host": "bad.lan", "startup": true, "startupOrder": "bad", "user": "bmr" },
                  { "name": "minus", "host": "minus.lan", "startup": true, "startupOrder": -4, "user": "bmr" } ] }
                """);
            IReadOnlyList<SavedSession> bad = new SavedSessionStore(path).Load().Sessions;
            Assert.AreEqual(0, bad.Single(session => session.Name == "bad").StartupOrder, "a string order is no place");
            Assert.AreEqual(0, bad.Single(session => session.Name == "minus").StartupOrder, "a negative order is no place");
            Assert.AreEqual("minus.lan", bad.Single(session => session.Name == "minus").Host, "the rest of the file is kept");

            // The active tab: startupActive is written only when true, false when missing.
            File.WriteAllText(path, """
                { "version": 5, "sessions": [
                  { "name": "act", "host": "act.lan", "startup": true, "startupActive": true },
                  { "name": "plain", "host": "plain.lan", "startup": true } ] }
                """);
            IReadOnlyList<SavedSession> marked = new SavedSessionStore(path).Load().Sessions;
            Assert.IsTrue(marked.Single(session => session.Name == "act").StartupActive, "a session with startupActive reads true");
            Assert.IsFalse(marked.Single(session => session.Name == "plain").StartupActive, "a session without it reads false");
            new SavedSessionStore(path).Save(marked);
            using (JsonDocument activeDocument = JsonDocument.Parse(File.ReadAllText(path)))
            {
                JsonElement actRow = activeDocument.RootElement.GetProperty("sessions").EnumerateArray()
                    .Single(session => session.GetProperty("name").GetString() == "act");
                JsonElement plainRow = activeDocument.RootElement.GetProperty("sessions").EnumerateArray()
                    .Single(session => session.GetProperty("name").GetString() == "plain");
                Assert.IsTrue(actRow.GetProperty("startupActive").GetBoolean(), "startupActive is written true");
                Assert.IsFalse(plainRow.TryGetProperty("startupActive", out _), "a session without it is written without the property");
            }

            SavedSession[] ab = [Session("a", host: "a.lan"), Session("b", host: "b.lan")];
            IReadOnlyList<SavedSession> onlyB = SavedSessionStore.WithStartupOrder(ab, ["a", "b"], "b");
            Assert.IsFalse(onlyB.Single(session => session.Name == "a").StartupActive, "a is not active");
            Assert.IsTrue(onlyB.Single(session => session.Name == "b").StartupActive, "b is active");
            IReadOnlyList<SavedSession> nobody = SavedSessionStore.WithStartupOrder(ab, ["a"], "b");
            Assert.IsFalse(nobody.Any(session => session.StartupActive), "b is not at startup, so nobody is active");

            SavedSession[] activeSet =
            [
                x with { Startup = true, StartupOrder = 1, StartupActive = true },
                y with { Startup = true, StartupOrder = 2 },
            ];
            (IReadOnlyList<SavedSession> cleared, _) = SavedSessionStore.StartupForForm(activeSet, "x", false);
            Assert.IsFalse(cleared.Single(session => session.Name == "x").StartupActive, "unticking connect at startup clears startupActive");

            SavedSession[] twoMarked =
            [
                y with { Startup = true, StartupOrder = 2, StartupActive = true },
                x with { Startup = true, StartupOrder = 1, StartupActive = true },
            ];
            Assert.AreEqual(
                "x",
                SavedSessionStore.ActiveStartup(SavedSessionStore.InStartupOrder(twoMarked))?.Name,
                "the first in startup order is active");
            Assert.IsNull(
                SavedSessionStore.ActiveStartup([x with { Startup = true, StartupOrder = 1 }]),
                "no mark is no active startup session");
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
        // The store cache never evicts: drop this test's entries (vetting M-24).
        SavedSessionStore.Forget(_path);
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
        string terminal = TerminalTypes.Default,
        string wakeMac = "",
        int? wakeWait = null,
        string colour = "",
        string commands = "") => new()
    {
        Name = name,
        Folder = folder,
        Host = host,
        Port = port,
        User = user,
        Auth = auth,
        KeyPath = keyPath,
        Terminal = terminal,
        WakeMac = wakeMac,
        WakeWait = wakeWait,
        Colour = colour,
        Commands = commands,
    };

    private void Write(string json) => File.WriteAllText(_path, json);

    private static void AssertFolders(IReadOnlyList<string> folders, params string[] expected) =>
        CollectionAssert.AreEqual(expected, folders.ToArray());

    private SavedSessionStore Store => new(_path);

    [TestMethod]
    public void A_version_4_file_keeps_the_order_it_showed_and_saves_as_version_5()
    {
        Write("""
            { "version": 4, "folders": ["work", "home"], "sessions": [
              { "name": "z", "folder": "work", "host": "z.lan" },
              { "name": "a", "folder": "work", "host": "a.lan" },
              { "name": "m", "folder": "home", "host": "m.lan" } ] }
            """);

        var store = new SavedSessionStore(_path);
        SavedSessionLoadResult loaded = store.Load();
        Assert.AreEqual(
            "a,m,z",
            string.Join(',', loaded.Sessions.Select(session => session.Name)),
            "a v4 file keeps the order it showed (by name)");
        AssertFolders(loaded.Folders, "home", "work");

        store.Save(loaded.Sessions);
        StringAssert.Contains(File.ReadAllText(_path), "\"version\": 5", "written back as v5");
        Assert.IsTrue(File.Exists(Path.Combine(_directory, "sessions.v4.json")), "the v4 backup");
    }

    [TestMethod]
    public void Moves_stay_in_the_folder_and_at_the_edges()
    {
        SavedSession[] all =
            [Session("a"), Session("b"), Session("c"), Session("x", folder: "home"), Session("y", folder: "home")];

        Assert.AreEqual("b,a,c,x,y", Join(SavedSessionStore.Move(all, "b", -1)));
        Assert.AreEqual("a,c,b,x,y", Join(SavedSessionStore.Move(all, "b", 1)));
        Assert.AreEqual("a,b,c,y,x", Join(SavedSessionStore.Move(all, "y", -1)));
        Assert.AreEqual("a,b,c,x,y", Join(SavedSessionStore.Move(all, "c", 1)), "no cross-folder move");
        Assert.AreEqual("a,b,c,x,y", Join(SavedSessionStore.Move(all, "x", -1)), "the top of its folder");
        Assert.AreEqual("a,b,c,x,y", Join(SavedSessionStore.Move(all, "a", -1)), "the top row");
    }

    [TestMethod]
    public void A_folder_sorts_ignoring_case_and_a_session_moves_between_rows()
    {
        SavedSession[] all = [Session("zeta"), Session("alpha"), Session("Mid"), Session("x", folder: "home")];

        Assert.AreEqual("alpha,Mid,zeta,x", Join(SavedSessionStore.SortFolder(all, string.Empty, descending: false)));
        Assert.AreEqual("zeta,Mid,alpha,x", Join(SavedSessionStore.SortFolder(all, string.Empty, descending: true)));

        Assert.AreEqual(
            "zeta,x,alpha,Mid",
            Join(SavedSessionStore.MoveTo(all, "x", string.Empty, 1)),
            "x lands at the second top-level row");
        Assert.AreEqual("home,work", string.Join(',', SavedSessionStore.MoveFolder(["work", "home"], "work", 1)));
    }

    private static string Join(IReadOnlyList<SavedSession> sessions) => string.Join(',', Names(sessions));

    private static string[] Names(IReadOnlyList<SavedSession> sessions) => [.. sessions.Select(session => session.Name)];

    [TestMethod]
    public void An_old_file_of_any_version_keeps_the_order_it_showed()
    {
        foreach (int version in new[] { 1, 2, 3 })
        {
            File.Delete(_path);
            foreach (string old in Directory.GetFiles(_directory, "sessions.v*.json"))
            {
                File.Delete(old);
            }

            // v1 had no folders: its sessions are top-level and keep the sorted order.
            string json = version == 1
                ? $$"""
                    { "version": 1, "sessions": [
                      { "name": "b", "target": "bmr@b.lan:22", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                      { "name": "A", "target": "bmr@a.lan:22", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                      { "name": "c", "target": "bmr@c.lan:22", "auth": "key", "keyPath": "", "terminal": "xterm-256color" } ] }
                    """
                : $$"""
                    { "version": {{version}}, "sessions": [
                      { "name": "b", "folder": "zz", "host": "b.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                      { "name": "A", "folder": "aa", "host": "a.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                      { "name": "c", "folder": "zz", "host": "c.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" } ] }
                    """;
            Write(json);

            var store = new SavedSessionStore(_path);
            SavedSessionLoadResult loaded = store.Load();
            Assert.IsNull(loaded.Error, $"v{version}");
            Assert.AreEqual("A,b,c", string.Join(',', loaded.Sessions.Select(session => session.Name)), $"v{version} keeps the order it showed");
            Assert.AreEqual(version == 1 ? string.Empty : "aa,zz", string.Join(',', loaded.Folders), $"v{version} folders keep the order they showed");

            store.Save(loaded.Sessions);
            using JsonDocument saved = JsonDocument.Parse(File.ReadAllText(_path));
            Assert.AreEqual(5, saved.RootElement.GetProperty("version").GetInt32(), $"v{version} saves as v5");
            string[] names = [.. saved.RootElement.GetProperty("sessions").EnumerateArray().Select(session => session.GetProperty("name").GetString()!)];
            Assert.AreEqual("A,b,c", string.Join(',', names), $"v{version} saves that order");
        }
    }

    [TestMethod]
    public void Moving_into_a_folder_puts_the_session_at_its_bottom()
    {
        var store = Store;
        store.Save([Session(name: "scratch"), Session(name: "nas", folder: "home"), Session(name: "pi", folder: "home")]);

        _ = store.MoveToFolder(store.Load().Sessions, "scratch", "home");

        Assert.AreEqual("nas,pi,scratch", Join(store.Load().Sessions));
    }

    [TestMethod]
    public void A_file_over_the_size_cap_is_refused()
    {
        File.WriteAllText(_path, new string('x', (int)SavedSessionStore.MaxFileBytes + 1));

        SavedSessionLoadResult result = Store.Load();

        Assert.IsNotNull(result.Error);
        StringAssert.Contains(result.Error, "too large");
        Assert.AreEqual(0, result.Sessions.Count);

        // Nor is one written: the next start would have no sessions, and the save after it no backup.
        File.Delete(_path);
        SavedSessionStore store = Store;
        _ = store.Load();
        store.Save([new SavedSession { Name = "first", Host = "nas" }]);
        store.Save([new SavedSession { Name = "good", Host = "nas" }]);
        string big = string.Join('\n', Enumerable.Range(0, 32).Select(i => $"V{i}={new string('&', 1000)}"));
        InvalidOperationException refused = Assert.ThrowsExactly<InvalidOperationException>(
            () => store.Save([.. Enumerable.Range(0, 100).Select(i => new SavedSession { Name = $"s{i}", Host = "nas", Environment = big })]));
        Assert.AreEqual("the sessions would be larger than sessions.json can be", refused.Message);
        Assert.AreEqual("good", Store.Load().Sessions.Single().Name, "the file is as it was");
        StringAssert.Contains(File.ReadAllText(_path + ".bak"), "first", "and so is the backup");
    }

    [TestMethod]
    public void A_null_session_is_a_one_line_error()
    {
        Write("""{"version":4,"folders":[],"sessions":[null]}""");

        SavedSessionLoadResult result = Store.Load();

        Assert.IsNotNull(result.Error);
        StringAssert.Contains(result.Error, "not a session");
        Assert.AreEqual(0, result.Sessions.Count);
    }

    [TestMethod]
    public async Task Two_stores_saving_at_once_leave_one_winner()
    {
        SavedSession first = Session(name: "first");
        SavedSession second = Session(name: "second");
        SavedSessionStore a = Store;
        SavedSessionStore b = Store;
        Assert.IsNull(a.Load().Error);
        Assert.IsNull(b.Load().Error);

        Task saveA = Task.Run(() => a.Save([first]));
        Task saveB = Task.Run(() => b.Save([second]));
        Exception? failure = null;
        try
        {
            await Task.WhenAll(saveA, saveB);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            failure = ex;
        }

        Assert.IsNotNull(failure, "the loser must report the outside change");
        StringAssert.Contains(failure.Message, "changed outside this window");
        SavedSessionLoadResult result = Store.Load();
        Assert.IsNull(result.Error);
        Assert.AreEqual(1, result.Sessions.Count, "one complete list, not a mix");
    }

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

    private static SavedSession Rdp() => new()
    {
        Name = "dc",
        Host = "dc.lan",
        Port = SavedSession.DefaultRdpPort,
        User = @"CORP\bmr",
        Auth = SavedSessionAuth.Password,
        Protocol = SessionProtocol.Rdp,
    };

    [TestMethod]
    public void A_version_2_file_is_ssh_and_saves_as_version_5_with_a_backup()
    {
        const string version2 = """
            {
              "version": 2,
              "sessions": [
                { "name": "nas", "folder": "", "host": "nas.lan", "port": 22, "user": "bmr",
                  "auth": "key", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color" }
              ]
            }
            """;
        Write(version2);
        var store = Store;
        SavedSessionLoadResult loaded = store.Load();
        Assert.IsNull(loaded.Error);
        Assert.AreEqual(2, loaded.Version);
        Assert.AreEqual(SessionProtocol.Ssh, loaded.Sessions.Single().Protocol);

        store.Save(loaded.Sessions);
        string saved = File.ReadAllText(_path);
        StringAssert.Contains(saved, "\"version\": 5");
        StringAssert.Contains(saved, "\"protocol\": \"ssh\"");
        Assert.IsFalse(saved.Contains("\"rdp\"", StringComparison.Ordinal), "an ssh session has no rdp block");
        string backupPath = Path.Combine(_directory, "sessions.v2.json");
        Assert.AreEqual(version2, File.ReadAllText(backupPath));

        store.Save(loaded.Sessions);
        Assert.AreEqual(version2, File.ReadAllText(backupPath), "the backup is written once");
    }

    [TestMethod]
    public void An_rdp_session_round_trips()
    {
        var store = Store;
        SavedSession session = Rdp() with
        {
            Rdp = new RdpSettings { Drives = true, Audio = RdpAudio.Off, Keys = RdpKeys.FullScreen, LeaveKeys = true },
        };
        store.Save([session]);

        SavedSession loaded = store.Load().Sessions.Single();

        Assert.AreEqual(session, loaded);
        string json = File.ReadAllText(_path);
        StringAssert.Contains(json, "\"protocol\": \"rdp\"");
        StringAssert.Contains(json, "\"rdp\"");
        StringAssert.Contains(json, "\"drives\": true");
        StringAssert.Contains(json, "\"audio\": \"off\"");
        StringAssert.Contains(json, "\"keys\": \"fullScreen\"");
    }

    [TestMethod]
    public void An_rdp_file_with_an_ssh_only_field_is_refused_not_cleared()
    {
        const string version3 = """
            {
              "version": 3,
              "sessions": [
                { "name": "dc", "folder": "", "host": "dc.lan", "port": 3389, "user": "bmr",
                  "auth": "password", "keyPath": "~/.ssh/id_ed25519", "terminal": "xterm-256color",
                  "protocol": "rdp", "rdp": {} }
              ]
            }
            """;
        Write(version3);

        SavedSessionLoadResult loaded = Store.Load();

        Assert.IsNotNull(loaded.Error);
        StringAssert.Contains(loaded.Error, "key path does not apply to an rdp session");
        Assert.AreEqual(version3, File.ReadAllText(_path), "a bad file is reported, not changed");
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
    public void Kerberos_and_an_empty_user_round_trip_and_resolve_like_putty()
    {
        var store = Store;
        SavedSession windows = Session(name: "windows", user: "", auth: SavedSessionAuth.Kerberos, keyPath: "") with { Font = "Consolas", FontSize = 12 };
        SavedSession ask = windows with { Name = "ask", AskUser = true };
        store.Save([windows, ask]);

        SavedSession[] loaded = store.Load().Sessions.ToArray();
        CollectionAssert.AreEqual(new[] { windows, ask }, loaded);
        StringAssert.Contains(File.ReadAllText(_path), "\"auth\": \"kerberos\"");
        Assert.AreEqual(Environment.UserName, loaded[0].EffectiveUser, "empty: the Windows user name");
        Assert.AreEqual($"{Environment.UserName}@nas.lan", loaded[0].Target);
        Assert.AreEqual(string.Empty, loaded[1].EffectiveUser, "empty and asking: no user until login as");
        Assert.AreEqual("bmr", (ask with { User = "bmr" }).EffectiveUser, "a typed user always wins");
        Assert.AreEqual("kerberos", loaded[0].AuthDisplay);
        Assert.AreEqual("ask", loaded[1].UserDisplay);
    }

    [TestMethod]
    public void Environment_lines_parse_and_unsafe_ones_are_refused()
    {
        Assert.IsTrue(SavedSession.TryParseEnvironment("LANG=C.UTF-8\r\n\n  \nLC_ALL=en_US.UTF-8\nEMPTY=\nA=b=c", out var pairs, out _));
        CollectionAssert.AreEqual(
            new KeyValuePair<string, string>[] { new("LANG", "C.UTF-8"), new("LC_ALL", "en_US.UTF-8"), new("EMPTY", ""), new("A", "b=c") },
            pairs.ToArray());

        foreach (string bad in new[] { "=x", "1X=y", "A-B=c", "A B=c", "NOVALUE", "A=\u001b[31m", "A=b\tc" })
        {
            Assert.IsFalse(SavedSession.TryParseEnvironment(bad, out _, out string error), bad);
            StringAssert.StartsWith(error, "environment: ");
        }

        string many = string.Join('\n', Enumerable.Range(0, 33).Select(i => $"V{i}=x"));
        Assert.IsFalse(SavedSession.TryParseEnvironment(many, out _, out _), "at most 32");
    }

    [TestMethod]
    public void Advanced_options_round_trip_and_default_to_the_settings()
    {
        var store = Store;
        SavedSession set = Session() with { KeepAlive = 0, Compression = true, Environment = "LANG=C.UTF-8\nTZ=UTC", Forwards = "L 8080:db:5432\nD 1080", Proxy = "socks5://proxy.lan:1080", Log = true };
        SavedSession unset = Session(name: "plain");
        store.Save([set, unset]);
        SavedSession[] loaded = store.Load().Sessions.ToArray();
        CollectionAssert.AreEqual(new[] { set, unset }, loaded);
        string saved = File.ReadAllText(_path);
        StringAssert.Contains(saved, "\"log\": true", "the logged session writes it");
        StringAssert.Contains(saved, "\"proxy\": \"socks5://proxy.lan:1080\"");

        var settings = new AppSettings { KeepAliveSeconds = 45, Compression = false };
        ConnectOptions own = loaded[0].OptionsWith(settings);
        Assert.AreEqual(TimeSpan.Zero, own.KeepAlive, "the session's 0: off");
        Assert.IsTrue(own.Compression);
        Assert.AreEqual("LANG=C.UTF-8,TZ=UTC", string.Join(",", own.Environment.Select(pair => $"{pair.Key}={pair.Value}")));
        Assert.AreEqual("L 8080,D 1080", string.Join(",", own.Forwards.Select(forward => forward.Display)));
        Assert.IsFalse(SavedSession.TryValidate(Session() with { Forwards = "L 8080" }, out string error));
        StringAssert.StartsWith(error, "forward: ");

        ConnectOptions defaults = loaded[1].OptionsWith(settings with { Compression = true });
        Assert.AreEqual(TimeSpan.FromSeconds(45), defaults.KeepAlive, "the settings page's keepalive");
        Assert.IsTrue(defaults.Compression, "the settings page's compression");
        Assert.AreEqual(0, defaults.Environment.Count);
    }

    [TestMethod]
    public void Version_2_round_trips_every_field()
    {
        var store = Store;
        SavedSession[] sessions =
        [
            Session(folder: "home", terminal: TerminalTypes.Direct, colour: "green", commands: "a = one\nb = two"),
            Session(
                name: "pi",
                host: "pi",
                port: 2200,
                user: "root",
                auth: SavedSessionAuth.Password,
                keyPath: "",
                terminal: TerminalTypes.Xterm,
                wakeMac: "9c:6b:00:86:08:9e",
                wakeWait: 30),
        ];

        store.Save(sessions);
        SavedSessionLoadResult loaded = store.Load();

        Assert.IsNull(loaded.Error);
        Assert.AreEqual(5, loaded.Version);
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
        File.WriteAllText(_path, """
            { "version": 5, "folders": ["prod", "lab"],
              "folderColours": { "prod": "red" },
              "sessions": [
                { "name": "p1", "folder": "prod", "host": "h1", "port": 22, "user": "u", "auth": "key" },
                { "name": "p2", "folder": "prod", "host": "h2", "port": 22, "user": "u", "auth": "key", "colour": "green" },
                { "name": "l1", "folder": "lab", "host": "h3", "port": 22, "user": "u", "auth": "key" },
                { "name": "n1", "folder": "", "host": "h4", "port": 22, "user": "u", "auth": "key" } ] }
            """);
        var mapStore = new SavedSessionStore(_path);
        SavedSessionLoadResult mapLoad = mapStore.Load();
        Assert.IsNull(mapLoad.Error);
        Assert.AreEqual("red", mapLoad.FolderColours["prod"], "a folder's colour is read");
        Assert.AreEqual("red", mapStore.ColourOf(mapLoad.Sessions.Single(session => session.Name == "p1")), "a folder's colour reaches its session");
        Assert.AreEqual("green", mapStore.ColourOf(mapLoad.Sessions.Single(session => session.Name == "p2")), "its own colour wins");
        Assert.AreEqual(string.Empty, mapStore.ColourOf(mapLoad.Sessions.Single(session => session.Name == "l1")), "another folder has none");
        Assert.AreEqual(string.Empty, mapStore.ColourOf(mapLoad.Sessions.Single(session => session.Name == "n1")), "no folder has none");
        mapStore.Save(mapLoad.Sessions);
        Assert.AreEqual("red", new SavedSessionStore(_path).Load().FolderColours["prod"], "a save keeps the map");
        IReadOnlyList<SavedSession> live = mapStore.RenameFolder(mapLoad.Sessions, "prod", "live");
        SavedSessionLoadResult renamedMap = new SavedSessionStore(_path).Load();
        Assert.AreEqual("red", renamedMap.FolderColours["live"], "a rename moves the entry");
        mapStore.Save(live.Select(session => session.Folder == "live" ? session with { Folder = string.Empty } : session).ToList());
        mapStore.SaveFolders(["lab"]);
        Assert.IsFalse(new SavedSessionStore(_path).Load().FolderColours.ContainsKey("live"), "deleting the folder drops the entry");
        Assert.AreEqual(0, new SavedSessionStore(_path).Load().FolderColours.Count, "no map writes no entries");
        File.WriteAllText(_path, """{ "version": 5, "folders": ["prod"], "folderColours": { "prod": "pink" }, "sessions": [] }""");
        StringAssert.Contains(new SavedSessionStore(_path).Load().Error, "folder colour: prod must be a folder with one of red, amber, green, blue, violet");
        File.WriteAllText(_path, """{ "version": 5, "folders": ["prod"], "folderColours": { "nowhere": "red" }, "sessions": [] }""");
        StringAssert.Contains(new SavedSessionStore(_path).Load().Error, "folder colour: nowhere must be a folder with one of red, amber, green, blue, violet");
        // What a newer build wrote stays when this one saves: at the top, on a session and in its rdp.
        File.WriteAllText(_path, """
            { "version": 5, "newTop": 1, "folders": [],
              "sessions": [ { "name": "w", "folder": "", "host": "h", "port": 3389, "user": "u", "auth": "password", "protocol": "rdp", "newField": 2, "rdp": { "newSwitch": 3 } } ] }
            """);
        var newer = new SavedSessionStore(_path);
        newer.Save([.. newer.Load().Sessions.Select(session => session with { Host = "h2" })]);
        string kept = File.ReadAllText(_path);
        StringAssert.Contains(kept, "\"h2\"", "the save is written");
        StringAssert.Contains(kept, "\"newTop\": 1", "the file's own unknown field");
        StringAssert.Contains(kept, "\"newField\": 2", "the session's");
        StringAssert.Contains(kept, "\"newSwitch\": 3", "its rdp's");

        string[] secondNames = document.RootElement
            .GetProperty("sessions")[1]
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();
        Assert.IsFalse(secondNames.Contains("colour"), "a session with no colour writes none");

        // A shared reader per path: the file is parsed once and re-read only when
        // its stamp changes; a write through any store is seen at the next read (P5).
        Write("""{ "version": 5, "sessions": [ { "name": "one", "host": "h1" } ] }""");
        SavedSessionStore shared = SavedSessionStore.SharedFor(_path);
        SavedSessionLoadResult firstRead = shared.Read();
        Assert.AreSame(firstRead, shared.Read(), "an unchanged file returns the same read");
        Assert.AreEqual(1, firstRead.Sessions.Count, "the shared reader sees the file");

        Write("""{ "version": 5, "sessions": [ { "name": "one", "host": "h1" }, { "name": "two", "host": "h2" } ] }""");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddSeconds(2));
        SavedSessionLoadResult changedRead = shared.Read();
        Assert.AreNotSame(firstRead, changedRead, "a changed file is read again");
        Assert.AreEqual(2, changedRead.Sessions.Count, "the new session is there");

        var saver = new SavedSessionStore(_path);
        saver.Save([Session(name: "three", host: "h3")]);
        SavedSessionLoadResult writtenRead = shared.Read();
        Assert.AreEqual("three", writtenRead.Sessions.Single().Name, "a write through another store is seen");
        Assert.AreSame(saver.LoadIfChanged(), writtenRead, "the shared reader adopts another store's save instead of parsing it (D37: Settings and Export read it)");

        Write("{ not json");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddSeconds(3));
        string? sharedError = shared.Read().Error;
        string? loadError = new SavedSessionStore(_path).Load().Error;
        Assert.IsNotNull(sharedError);
        Assert.AreEqual(loadError, sharedError, "the shared reader gives Load's error");

        Write("""{ "version": 5, "sessions": [ { "name": "one", "host": "h1" } ] }""");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddSeconds(4));
        SavedSessionLoadResult fixedRead = shared.Read();
        Assert.IsNull(fixedRead.Error, "the fixed file reads");
        Assert.AreEqual(1, fixedRead.Sessions.Count);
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
    public void A_version_3_file_gets_its_folders_from_its_sessions()
    {
        const string version3 = """
            {
              "version": 3,
              "sessions": [
                { "name": "nas", "folder": "home", "host": "nas.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                { "name": "dc", "folder": "Work", "host": "dc.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                { "name": "scratch", "folder": "", "host": "10.0.0.9", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" }
              ]
            }
            """;
        Write(version3);

        SavedSessionLoadResult loaded = Store.Load();

        Assert.IsNull(loaded.Error);
        Assert.AreEqual(3, loaded.Version);
        AssertFolders(loaded.Folders, "home", "Work");
        Assert.AreEqual(string.Empty, loaded.Sessions.Single(session => session.Name == "scratch").Folder);
    }

    [TestMethod]
    public void The_first_write_backs_up_version_3_once()
    {
        const string version3 = """
            {
              "version": 3,
              "sessions": [
                { "name": "nas", "folder": "home", "host": "nas.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" },
                { "name": "dc", "folder": "Work", "host": "dc.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" }
              ]
            }
            """;
        Write(version3);
        byte[] original = File.ReadAllBytes(_path);
        var store = Store;
        SavedSessionLoadResult loaded = store.Load();

        store.Save(loaded.Sessions);

        string backupPath = Path.Combine(_directory, "sessions.v3.json");
        CollectionAssert.AreEqual(original, File.ReadAllBytes(backupPath), "the original bytes are kept");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_path));
        Assert.AreEqual(5, document.RootElement.GetProperty("version").GetInt32());
        AssertFolders(
            [.. document.RootElement.GetProperty("folders").EnumerateArray().Select(folder => folder.GetString() ?? string.Empty)],
            "home",
            "Work");
        DateTime backupStamp = File.GetLastWriteTimeUtc(backupPath);

        store.Save(loaded.Sessions);

        CollectionAssert.AreEqual(original, File.ReadAllBytes(backupPath), "the backup is written once");
        Assert.AreEqual(backupStamp, File.GetLastWriteTimeUtc(backupPath), "a second save leaves the backup untouched");
    }

    [TestMethod]
    public void An_empty_folder_persists()
    {
        var store = Store;

        Assert.AreEqual("empty", store.CreateFolder("empty"));

        SavedSessionLoadResult loaded = new SavedSessionStore(_path).Load();
        Assert.IsNull(loaded.Error);
        AssertFolders(loaded.Folders, "empty");
        Assert.AreEqual(0, loaded.Sessions.Count);
    }

    [TestMethod]
    public void Creating_an_existing_folder_returns_its_spelling_without_writing()
    {
        var store = Store;
        store.Save([Session(folder: "home")]);
        store.Load();
        byte[] before = File.ReadAllBytes(_path);
        DateTime stamp = File.GetLastWriteTimeUtc(_path);
        Thread.Sleep(20);

        Assert.AreEqual("home", store.CreateFolder("HOME"));

        CollectionAssert.AreEqual(before, File.ReadAllBytes(_path));
        Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(_path), "no write");
    }

    [TestMethod]
    public void Deleting_a_folder_moves_its_sessions_to_the_top_level()
    {
        var store = Store;
        SavedSession nas = Session(name: "nas", folder: "home");
        SavedSession pi = Session(name: "pi", folder: "home", host: "pi.lan");
        SavedSession dc = Session(name: "dc", folder: "work", host: "dc.lan");
        store.Save([nas, pi, dc]);
        SavedSessionLoadResult loaded = store.Load();

        IReadOnlyList<SavedSession> updated = store.DeleteFolder(loaded.Sessions, "Home");

        Assert.AreEqual(3, updated.Count, "no session is lost");
        Assert.AreEqual(nas with { Folder = string.Empty }, updated.Single(session => session.Name == "nas"));
        Assert.AreEqual(pi with { Folder = string.Empty }, updated.Single(session => session.Name == "pi"));
        Assert.AreEqual(dc, updated.Single(session => session.Name == "dc"), "another folder is untouched");
        AssertFolders(store.Folders, "work");

        SavedSessionLoadResult after = store.Load();
        Assert.IsNull(after.Error);
        Assert.AreEqual(3, after.Sessions.Count);
        AssertFolders(after.Folders, "work");
    }

    [TestMethod]
    public void Deleting_an_unknown_folder_is_refused()
    {
        var store = Store;
        store.Save([Session(folder: "home")]);
        SavedSessionLoadResult loaded = store.Load();
        byte[] before = File.ReadAllBytes(_path);
        DateTime stamp = File.GetLastWriteTimeUtc(_path);
        Thread.Sleep(20);

        InvalidOperationException refused = Assert.ThrowsExactly<InvalidOperationException>(
            () => store.DeleteFolder(loaded.Sessions, "nope"));

        StringAssert.Contains(refused.Message, "folder 'nope' does not exist");
        CollectionAssert.AreEqual(before, File.ReadAllBytes(_path));
        Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(_path), "the file is untouched");
    }

    [TestMethod]
    public void Moving_a_session_takes_the_folders_spelling()
    {
        var store = Store;
        SavedSession nas = Session(name: "nas");
        SavedSession dc = Session(name: "dc", folder: "Work", host: "dc.lan");
        store.Save([nas, dc]);
        SavedSessionLoadResult loaded = store.Load();

        IReadOnlyList<SavedSession> updated = store.MoveToFolder(loaded.Sessions, "nas", "work");

        Assert.AreEqual("Work", updated.Single(session => session.Name == "nas").Folder);
        Assert.AreEqual(dc, updated.Single(session => session.Name == "dc"), "others are unchanged");
        SavedSessionLoadResult after = store.Load();
        Assert.AreEqual("Work", after.Sessions.Single(session => session.Name == "nas").Folder);
        AssertFolders(after.Folders, "Work");
    }

    [TestMethod]
    public void Moving_to_no_folder_and_to_the_same_folder()
    {
        var store = Store;
        store.Save([Session(name: "nas", folder: "Work"), Session(name: "dc", folder: "Work", host: "dc.lan")]);
        SavedSessionLoadResult loaded = store.Load();

        IReadOnlyList<SavedSession> moved = store.MoveToFolder(loaded.Sessions, "nas", string.Empty);
        Assert.AreEqual(string.Empty, moved.Single(session => session.Name == "nas").Folder);
        Assert.AreEqual("Work", moved.Single(session => session.Name == "dc").Folder, "others stay");
        AssertFolders(store.Folders, "Work");

        IReadOnlyList<SavedSession> again = store.MoveToFolder(moved, "nas", string.Empty);
        Assert.AreSame(moved, again, "a session already there writes nothing");
    }

    [TestMethod]
    public void Moving_to_an_unknown_folder_or_session_is_refused()
    {
        var store = Store;
        store.Save([Session(name: "nas", folder: "home"), Session(name: "dc", folder: "work", host: "dc.lan")]);
        SavedSessionLoadResult loaded = store.Load();

        InvalidOperationException folder = Assert.ThrowsExactly<InvalidOperationException>(
            () => store.MoveToFolder(loaded.Sessions, "nas", "nope"));
        StringAssert.Contains(folder.Message, "folder 'nope' does not exist");

        InvalidOperationException session = Assert.ThrowsExactly<InvalidOperationException>(
            () => store.MoveToFolder(loaded.Sessions, "nope", "home"));
        StringAssert.Contains(session.Message, "session 'nope' does not exist");
    }

    [TestMethod]
    public void Renaming_an_empty_folder()
    {
        var store = Store;
        store.Save([Session()]);
        store.CreateFolder("empty");
        SavedSessionLoadResult loaded = store.Load();

        store.RenameFolder(loaded.Sessions, "empty", "spare");

        SavedSessionLoadResult after = store.Load();
        Assert.IsNull(after.Error);
        AssertFolders(after.Folders, "spare");
    }

    [TestMethod]
    public void A_session_in_a_folder_not_listed_is_refused()
    {
        const string version4 = """
            {
              "version": 4,
              "folders": [],
              "sessions": [
                { "name": "nas", "folder": "home", "host": "nas.lan", "port": 22, "user": "bmr", "auth": "key", "keyPath": "", "terminal": "xterm-256color" }
              ]
            }
            """;
        Write(version4);

        SavedSessionLoadResult loaded = Store.Load();

        Assert.AreEqual("sessions.json: session 'nas' names folder 'home', which is not in folders", loaded.Error);
        Assert.AreEqual(0, loaded.Sessions.Count);
        Assert.AreEqual(version4, File.ReadAllText(_path), "a bad file is reported, not changed");
    }

    [TestMethod]
    public void A_folder_listed_twice_is_refused()
    {
        Write("""{ "version": 4, "folders": ["home", "Home"], "sessions": [] }""");

        SavedSessionLoadResult loaded = Store.Load();

        Assert.AreEqual("sessions.json: folder 'Home' is listed twice", loaded.Error);
    }

    [TestMethod]
    public void Import_style_save_adds_new_folders()
    {
        var store = Store;
        store.Save([Session(name: "nas")]);
        store.Load();

        store.Save([Session(name: "nas"), Session(name: "db", folder: "lab", host: "db.lan")]);

        AssertFolders(store.Folders, "lab");
        AssertFolders(new SavedSessionStore(_path).Load().Folders, "lab");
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

        Assert.IsTrue(SavedSession.TryValidate(Session(user: ""), out _), "an empty user is the Windows user or asked for");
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
        Assert.IsFalse(SavedSession.TryValidate(
            Session(auth: SavedSessionAuth.Kerberos, keyPath: "~/.ssh/id_ed25519"), out _));

        Assert.IsFalse(SavedSession.TryValidate(Session(terminal: "vt100"), out _));

        Assert.IsTrue(SavedSession.TryValidate(Session() with { Font = "Consolas", FontSize = 12 }, out _));
        Assert.IsTrue(SavedSession.TryValidate(Session() with { Font = "", FontSize = 0 }, out _), "both default");
        Assert.IsFalse(SavedSession.TryValidate(Session() with { FontSize = 5 }, out _));
        Assert.IsFalse(SavedSession.TryValidate(Session() with { FontSize = -1 }, out _), "a size that is not a number");
        Assert.IsFalse(SavedSession.TryValidate(Session() with { Font = "A, B" }, out _));

        Assert.IsTrue(SavedSession.TryValidate(Session() with { KeepAlive = 0 }, out _), "0 is off");
        Assert.IsTrue(SavedSession.TryValidate(Session() with { KeepAlive = 3600 }, out _));
        Assert.IsFalse(SavedSession.TryValidate(Session() with { KeepAlive = 3601 }, out _));
        Assert.IsFalse(SavedSession.TryValidate(Session() with { KeepAlive = -1 }, out _), "a keepalive that is not a number");
        Assert.IsTrue(SavedSession.TryValidate(Session() with { Environment = "LANG=C.UTF-8\nLC_X=" }, out _));
        Assert.IsFalse(SavedSession.TryValidate(Session() with { Environment = "no equals" }, out _));
        Assert.IsTrue(SavedSession.TryValidate(Session() with { Colour = "green" }, out _));
        Assert.IsFalse(SavedSession.TryValidate(Session() with { Colour = "pink" }, out string colourError));
        Assert.IsTrue(SavedSession.TryValidate(Session() with { Commands = "a = one\nb = two" }, out _));
        foreach (string bad in new[]
        {
            string.Join('\n', Enumerable.Range(0, 21).Select(i => $"c{i} = echo {i}")),
            new string('n', 41) + " = text",
            "a = " + new string('t', 401),
            "no equals",
            "a = bad\ttext",
            "Same = one\nsame = two",
        })
        {
            Assert.IsFalse(SavedSession.TryValidate(Session() with { Commands = bad }, out string commandsError), bad);
            StringAssert.StartsWith(commandsError, "commands");
        }
        SavedSession a = Session(name: "a") with { Jump = "b" };
        SavedSession b = Session(name: "b") with { Jump = "a" };
        Assert.IsFalse(a.TryAsJump([a, b], out JumpHost? _ , out string loopError));
        Assert.AreEqual("jump hosts loop: a → b → a", loopError);
        SavedSession[] chain =
        [
            Session(name: "far") with { Jump = "c" },
            Session(name: "c") with { Jump = "b" },
            Session(name: "b") with { Jump = "a" },
            Session(name: "a"),
        ];
        Assert.IsTrue(chain[0].TryAsJump(chain, out JumpHost? chainJump, out string chainError));
        Assert.AreEqual("c", chainJump!.Name);
        Assert.AreEqual("a", chainJump.Via!.Via!.Name);
        SavedSession[] five =
        [
            Session(name: "far") with { Jump = "d" },
            Session(name: "d") with { Jump = "c" },
            Session(name: "c") with { Jump = "b" },
            Session(name: "b") with { Jump = "a" },
            Session(name: "a") with { Jump = "z" },
            Session(name: "z"),
        ];
        Assert.IsFalse(five[0].TryAsJump(five, out JumpHost? _, out string tooLong));
        Assert.AreEqual("jump hosts: at most 4 in a chain (far → d → c → b → a → …)", tooLong);
        Assert.IsFalse(SavedSession.TryValidate(Session() with { Colour = "pink" }, out _));
        Assert.AreEqual("colour must be one of red, amber, green, blue, violet", colourError);
        Assert.IsFalse(SavedSession.TryValidate(Session(terminal: ""), out _));
        Assert.IsTrue(SavedSession.TryValidate(Session(terminal: TerminalTypes.Xterm), out _));

        // The saved-session limit: 2,000 save, 2,001 are refused with the message (F5).
        SavedSession[] twoThousand = [.. Enumerable.Range(0, 2000).Select(i => Session(name: $"limit{i:0000}"))];
        Store.Save(twoThousand);
        Assert.AreEqual(2000, new SavedSessionStore(_path).Load().Sessions.Count, "2,000 sessions save");
        InvalidOperationException tooMany = Assert.ThrowsExactly<InvalidOperationException>(
            () => Store.Save([.. twoThousand, Session(name: "limit-over")]));
        Assert.AreEqual("at most 2,000 saved sessions are supported", tooMany.Message);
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
        Assert.IsTrue(File.ReadAllText(_path).Contains("\"version\": 5", StringComparison.Ordinal));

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
        StringAssert.Contains(result.Error, "written by a newer GlitchPipe");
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
        AssertFolders(after.Folders, "work");
    }

    [TestMethod]
    public void Save_is_atomic_and_writes_version_5()
    {
        var store = Store;
        store.Save([Session()]);

        Assert.IsTrue(File.Exists(_path));
        Assert.IsFalse(File.Exists(_path + ".tmp"));
        Assert.IsTrue(File.ReadAllText(_path).Contains("\"version\": 5", StringComparison.Ordinal));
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

        CollectionAssert.AreEquivalent(SessionProperties.Where(name => name != "colour" && name != "commands").ToArray(), propertyNames);
    }

    [TestMethod]
    public void Forward_all_agent_keys_defaults_off_and_writes_only_when_true()
    {
        string path = Path.Combine(_directory, "ssh-forward-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """{ "version": 4, "sessions": [ { "name": "a", "host": "h", "forwardAgent": true } ] }""");
            var store = new SavedSessionStore(path);
            SavedSession scoped = store.Load().Sessions.Single();
            Assert.IsTrue(scoped.ForwardAgent);
            Assert.IsFalse(scoped.ForwardAllAgentKeys, "forwardAgent alone is scoped");

            store.Save([scoped with { ForwardAllAgentKeys = true }]);
            SavedSession all = store.Load().Sessions.Single();
            Assert.IsTrue(all.ForwardAllAgentKeys);
            Assert.IsFalse(File.ReadAllText(path).Contains("\"forwardAllAgentKeys\": false", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void LoadIfChanged_reuses_an_unchanged_file_and_rereads_a_changed_one()
    {
        string path = Path.Combine(_directory, "sessions-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """{ "version": 4, "sessions": [] }""");
            var store = new SavedSessionStore(path);
            SavedSessionLoadResult first = store.LoadIfChanged();
            Assert.AreSame(first, store.LoadIfChanged(), "an unchanged stamp returns the cached result");

            File.WriteAllText(path, """{ "version": 4, "sessions": [ { "name": "x", "host": "h" } ] }""");
            SavedSessionLoadResult changed = store.LoadIfChanged();
            Assert.AreNotSame(first, changed, "a changed file is read again");
            Assert.AreEqual(1, changed.Sessions.Count);

            // A read that fails because another program holds the file is not
            // kept: once it lets go, the same stamp is read again (vetting R126-1).
            File.WriteAllText(path, """{ "version": 4, "sessions": [ { "name": "x", "host": "h" }, { "name": "y", "host": "h" } ] }""");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                SavedSessionLoadResult held = store.LoadIfChanged();
                Assert.IsNotNull(held.Error, "a held file gives the read error");
                StringAssert.Contains(held.Error, "could not read", held.Error);
            }

            SavedSessionLoadResult released = store.LoadIfChanged();
            Assert.IsNull(released.Error, "once the file is released, the same stamp loads again: " + released.Error);
            Assert.AreEqual(2, released.Sessions.Count, "the sessions load after the release");

            // The drawer, each tab and the sheets keep stores of their own but share
            // one parse (PLAN.md 4.1): a second store of the unchanged file takes the
            // first one's, a save hands its result over, and a store that read the file
            // before that save still refuses to write over it.
            var drawer = new SavedSessionStore(path);
            var tab = new SavedSessionStore(path);
            var late = new SavedSessionStore(path);
            SavedSessionLoadResult seen = drawer.LoadIfChanged();
            Assert.AreSame(seen, tab.LoadIfChanged(), "a second store of an unchanged file takes the parse the first one made");
            _ = late.LoadIfChanged();
            drawer.Save([.. seen.Sessions, Session("z", host: "z.lan")]);
            SavedSessionLoadResult afterSave = tab.LoadIfChanged();
            Assert.AreEqual(3, afterSave.Sessions.Count, "the other store sees the save");
            Assert.AreSame(afterSave, tab.LoadIfChanged(), "and keeps it as its cache");
            Assert.AreSame(drawer.LoadIfChanged(), afterSave, "the other store takes the save's own result: nothing parses what was just written");
            InvalidOperationException refused = Assert.ThrowsExactly<InvalidOperationException>(() => late.Save([.. seen.Sessions]), "a store that read the file before the save refuses to write over it");
            StringAssert.Contains(refused.Message, "changed outside this window");
        }
        finally
        {
            SavedSessionStore.Forget(path);
            File.Delete(path);
        }
    }

    [TestMethod]
    public void Every_save_keeps_the_file_before_it()
    {
        var store = new SavedSessionStore(_path);
        SavedSession a = Session();
        SavedSession b = Session("b", host: "b.lan");
        store.Save([a]);
        Assert.IsFalse(File.Exists(store.BackupFilePath), "no backup before the first save");
        string first = File.ReadAllText(_path);
        store.Save([a, b]);
        Assert.AreEqual(first, File.ReadAllText(store.BackupFilePath), "the backup is the file before the save");
        string second = File.ReadAllText(_path);
        store.Save([b]);
        Assert.AreEqual(second, File.ReadAllText(store.BackupFilePath), "each save replaces it");
        File.WriteAllText(_path, "not json");
        new SavedSessionStore(_path).Save([b]);
        Assert.AreEqual(second, File.ReadAllText(store.BackupFilePath), "a file that did not load is not kept as the backup");
    }

    [TestMethod]
    public void A_backup_replaces_a_file_that_does_not_load()
    {
        var store = new SavedSessionStore(_path);
        SavedSession a = Session();
        store.Save([a]);
        store.Save([a, Session("b", host: "b.lan")]);
        File.WriteAllText(_path, "not json");
        var fresh = new SavedSessionStore(_path);
        Assert.IsNotNull(fresh.Load().Error, "the bad file does not load");
        Assert.IsTrue(fresh.HasUsableBackup(), "the backup does");
        fresh.UseBackup();
        SavedSessionLoadResult back = fresh.Load();
        Assert.IsNull(back.Error, "the backup is the file now");
        Assert.AreEqual("nas", back.Sessions.Single().Name, "the backup's session");
        Assert.AreEqual("not json", File.ReadAllText(fresh.BadFilePath), "the bad file is kept");

        // A null folder colour is a load error, not a crash (H-6), and a save
        // never replaces a file that did not load (H-8).
        File.WriteAllText(_path, """{"version":5,"folders":["Work"],"folderColours":{"Work":null},"sessions":[]}""");
        var broken = new SavedSessionStore(_path);
        Assert.IsNotNull(broken.Load().Error, "a null colour is a load error");
        byte[] keptBytes = File.ReadAllBytes(_path);
        InvalidOperationException refused = Assert.ThrowsExactly<InvalidOperationException>(
            () => broken.Save([Session()]),
            "a save never replaces a file that did not load");
        Assert.AreEqual(SavedSessionStore.LoadFailedRefusal, refused.Message, "the refusal names the file and the backup");
        CollectionAssert.AreEqual(keptBytes, File.ReadAllBytes(_path), "a save never replaces a file that did not load");
        broken.UseBackup();
        Assert.IsNull(broken.Load().Error, "Use Backup is still offered after the refusal");

        // A file that is gone while its backup is there is no empty list: two
        // saves on top of it would replace the backup too.
        File.Delete(_path);
        var gone = new SavedSessionStore(_path);
        Assert.IsNotNull(gone.Load().Error, "a gone file with a backup is a load error");
        _ = Assert.ThrowsExactly<InvalidOperationException>(() => gone.Save([Session("c")]), "a save never starts anew over the backup");
        gone.UseBackup();
        Assert.AreEqual("nas", gone.Load().Sessions.Single().Name, "the backup is the file again");
        File.Delete(fresh.BackupFilePath);
        Assert.IsFalse(fresh.HasUsableBackup(), "no backup, none usable");
        File.WriteAllText(fresh.BackupFilePath, "not json");
        Assert.IsFalse(fresh.HasUsableBackup(), "a bad backup is not usable");
    }
}
