using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SavedSessionStoreTests
{
    private static readonly string[] SessionProperties = ["name", "target", "auth", "keyPath"];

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

    [TestMethod]
    public void Missing_file_is_an_empty_list()
    {
        SavedSessionLoadResult result = new SavedSessionStore(_path).Load();

        Assert.IsNull(result.Error);
        Assert.AreEqual(0, result.Sessions.Count);
        Assert.IsFalse(result.FileExists);
    }

    [TestMethod]
    public void Multiple_sessions_round_trip_with_and_without_tilde()
    {
        var store = new SavedSessionStore(_path);
        SavedSession[] sessions =
        [
            new()
            {
                Name = "nas",
                Target = "bmr@nas:22",
                Auth = SavedSessionAuth.Key,
                KeyPath = "~/.ssh/id_ed25519",
            },
            new()
            {
                Name = "pi",
                Target = "root@pi",
                Auth = SavedSessionAuth.Password,
            },
        ];

        store.Save(sessions);
        SavedSessionLoadResult loaded = store.Load();

        Assert.IsNull(loaded.Error);
        Assert.IsTrue(loaded.FileExists);
        CollectionAssert.AreEqual(sessions, loaded.Sessions.ToArray());
        Assert.AreEqual("~/.ssh/id_ed25519", loaded.Sessions[0].KeyPath);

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
    public void Malformed_file_is_reported_and_left_alone()
    {
        File.WriteAllText(_path, "{ this is not json");
        SavedSessionStore store = new(_path);

        SavedSessionLoadResult result = store.Load();

        Assert.IsNotNull(result.Error);
        Assert.IsTrue(result.FileExists);
        Assert.AreEqual("{ this is not json", File.ReadAllText(_path));
    }

    [TestMethod]
    public void Unknown_version_is_refused()
    {
        File.WriteAllText(_path, """{"version":99,"sessions":[]}""");

        SavedSessionLoadResult result = new SavedSessionStore(_path).Load();

        Assert.IsNotNull(result.Error);
        StringAssert.Contains(result.Error, "unsupported version");
    }

    [TestMethod]
    public void Duplicate_names_are_refused_case_insensitively()
    {
        var store = new SavedSessionStore(_path);
        SavedSession one = new()
        {
            Name = "nas",
            Target = "bmr@nas",
            Auth = SavedSessionAuth.Password,
        };
        SavedSession two = one with { Name = "NAS" };

        Assert.ThrowsExactly<InvalidOperationException>(() => store.Save([one, two]));
    }

    [TestMethod]
    public void Invalid_target_and_key_path_are_refused()
    {
        var store = new SavedSessionStore(_path);

        Assert.IsFalse(SavedSession.TryValidate(new SavedSession
        {
            Name = "bad",
            Target = "not-a-target",
            Auth = SavedSessionAuth.Password,
        }, out _));

        Assert.IsFalse(SavedSession.TryValidate(new SavedSession
        {
            Name = "bad",
            Target = "bmr@nas",
            Auth = SavedSessionAuth.Key,
        }, out _));

        Assert.IsFalse(SavedSession.TryValidate(new SavedSession
        {
            Name = "bad",
            Target = "bmr@nas",
            Auth = SavedSessionAuth.Password,
            KeyPath = "~/.ssh/id_ed25519",
        }, out _));

        Assert.ThrowsExactly<InvalidOperationException>(() => store.Save(
        [
            new SavedSession
            {
                Name = "bad",
                Target = "not-a-target",
                Auth = SavedSessionAuth.Password,
            },
        ]));
    }

    [TestMethod]
    public void Save_is_atomic_and_leaves_no_temporary_file()
    {
        var store = new SavedSessionStore(_path);
        store.Save(
        [
            new SavedSession
            {
                Name = "nas",
                Target = "bmr@nas",
                Auth = SavedSessionAuth.Password,
            },
        ]);

        Assert.IsTrue(File.Exists(_path));
        Assert.IsFalse(File.Exists(_path + ".tmp"));
        Assert.IsTrue(File.ReadAllText(_path).Contains("\"version\": 1", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Serialized_file_has_no_secret_fields()
    {
        var store = new SavedSessionStore(_path);
        store.Save(
        [
            new SavedSession
            {
                Name = "nas",
                Target = "bmr@nas",
                Auth = SavedSessionAuth.Key,
                KeyPath = "~/.ssh/id_ed25519",
            },
        ]);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_path));
        string[] propertyNames = document.RootElement
            .GetProperty("sessions")[0]
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();

        CollectionAssert.AreEquivalent(SessionProperties, propertyNames);
    }
}
