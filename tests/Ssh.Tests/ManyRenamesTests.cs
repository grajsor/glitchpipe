using System.IO;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>Renaming many files at once (PLAN.md 7.1): no file is replaced, and none keeps a name in between.</summary>
[TestClass]
public sealed class ManyRenamesTests
{
    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ssh-local-files", Guid.NewGuid().ToString("N"));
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
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task Renaming_many_swaps_names_and_never_replaces_a_file()
    {
        // Two that swap, three that go round, and three that move up one into each other's place.
        Make("a", "b", "c", "d", "e", "1", "2", "3");
        List<Renaming> all = await RenameAsync(("a", "b"), ("b", "a"), ("c", "d"), ("d", "e"), ("e", "c"), ("1", "2"), ("2", "3"), ("3", "4"));
        Assert.AreEqual("2=1 3=2 4=3 a=b b=a c=e d=c e=d", Files());
        Assert.IsTrue(all.TrueForAll(one => one.Now == one.To && one.Problem.Length == 0), "each says that it has its new name");

        // A name that is there: that one is refused, the others go on.
        Make("free", "x", "taken");
        all = await RenameAsync(("x", "taken"), ("free", "renamed"));
        Assert.AreEqual("renamed=free taken=taken x=x", Files());
        Assert.AreEqual("x", all[0].Now);
        Assert.AreEqual("already there", all[0].Problem);

        // One of three that go round cannot be renamed: all have their old names again.
        Make("c", "d", "e");
        using (new FileStream(Path.Combine(_directory, "d"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            all = await RenameAsync(("c", "d"), ("d", "e"), ("e", "c"));
        }

        Assert.AreEqual("c=c d=d e=e", Files());
        Assert.IsTrue(all.TrueForAll(one => one.Now == one.From && one.Problem.Length > 0), "each says why it has its old name");
    }

    private async Task<List<Renaming>> RenameAsync(params (string From, string To)[] names)
    {
        List<Renaming> all = [.. names.Select((name, file) => new Renaming(file, name.From, name.To))];
        await new ManyRenames(new LocalFiles(), _directory, _ => false, CancellationToken.None).RunAsync(all);
        return all;
    }

    /// <summary>Only these files, each with its own name in it.</summary>
    private void Make(params string[] names)
    {
        foreach (string old in Directory.GetFiles(_directory))
        {
            File.Delete(old);
        }

        foreach (string name in names)
        {
            File.WriteAllText(Path.Combine(_directory, name), name);
        }
    }

    /// <summary>Every file there is, with what is in it.</summary>
    private string Files() => string.Join(' ', Directory.GetFiles(_directory).Order(StringComparer.Ordinal).Select(path => $"{Path.GetFileName(path)}={File.ReadAllText(path)}"));
}
