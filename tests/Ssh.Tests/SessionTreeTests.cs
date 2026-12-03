using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SessionTreeTests
{
    private static readonly string[] Folders = ["home", "work", "empty"];

    private static readonly string[] NoFilterRows =
        ["S scratch", "F home 2 true", "S nas", "S pi", "F work 1 true", "S dc", "F empty 0 true"];

    private static readonly string[] CollapsedHomeRows =
        ["S scratch", "F home 2 false", "F work 1 true", "S dc", "F empty 0 true"];

    private static readonly string[] NasFilterRows = ["F home 1 true", "S nas"];

    private static readonly string[] HomeFilterRows = ["F home 2 true", "S nas", "S pi"];

    private static SavedSession Session(string name, string folder = "", string host = "", string user = "bmr") => new()
    {
        Name = name,
        Folder = folder,
        Host = host.Length > 0 ? host : $"{name}.lan",
        User = user,
    };

    private static IReadOnlyList<SavedSession> Fixture() =>
    [
        Session("scratch", host: "10.0.0.9"),
        Session("nas", folder: "home", host: "nas.lan"),
        Session("pi", folder: "home", host: "pi.lan"),
        Session("dc", folder: "work", host: "dc.lan", user: "admin"),
    ];

    private static string[] Rows(IReadOnlyList<SessionTreeRow> rows) =>
        [.. rows.Select(row => row.Kind == SessionTreeRowKind.Folder
            ? $"F {row.Folder} {row.Count} {row.Expanded.ToString().ToLowerInvariant()}"
            : $"S {row.Session!.Name}")];

    private static string[] Build(string filter = "", params string[] collapsed) =>
        Rows(SessionTree.Build(Fixture(), Folders, filter, new HashSet<string>(collapsed, StringComparer.OrdinalIgnoreCase)));

    [TestMethod]
    public void Everything_shows_with_no_filter()
    {
        CollectionAssert.AreEqual(NoFilterRows, Build());
    }

    [TestMethod]
    public void A_collapsed_folder_hides_its_sessions()
    {
        CollectionAssert.AreEqual(CollapsedHomeRows, Build(string.Empty, "HOME"));
    }

    [TestMethod]
    public void A_filter_shows_matching_sessions_under_open_folders()
    {
        CollectionAssert.AreEqual(NasFilterRows, Build("nas", "home"));
    }

    [TestMethod]
    public void A_folder_name_matches_its_sessions()
    {
        CollectionAssert.AreEqual(HomeFilterRows, Build("home"));
    }

    [TestMethod]
    public void A_filter_with_no_match_is_empty()
    {
        Assert.AreEqual(0, Build("zzz").Length);
    }

    [TestMethod]
    public void Drop_targets()
    {
        IReadOnlyList<SessionTreeRow> rows = SessionTree.Build(Fixture(), Folders, string.Empty, new HashSet<string>());

        Assert.AreEqual(7, rows.Count);
        Assert.AreEqual(string.Empty, SessionTree.DropFolder(rows, 0), "a top-level session");
        Assert.AreEqual("home", SessionTree.DropFolder(rows, 1), "the first folder header");
        Assert.AreEqual("home", SessionTree.DropFolder(rows, 2), "a session inside a folder");
        Assert.AreEqual("work", SessionTree.DropFolder(rows, 4), "the second folder header");
        Assert.AreEqual(string.Empty, SessionTree.DropFolder(rows, rows.Count));
    }

    [TestMethod]
    public void Letting_go_outside_the_tree_moves_nothing()
    {
        IReadOnlyList<SessionTreeRow> rows = SessionTree.Build(Fixture(), Folders, string.Empty, new HashSet<string>());

        Assert.AreEqual("home", SessionTree.DropTarget(rows, -1, DropArea.Outside, from: "home"), "the footer, the terminal");
        Assert.AreEqual("home", SessionTree.DropTarget(rows, 5, DropArea.Outside, from: "home"), "outside wins over a stale row");
        Assert.AreEqual("home", SessionTree.DropTarget(rows, -1, DropArea.Tree, from: "home"), "the empty space below the rows: a slip there moves nothing");
        Assert.AreEqual("home", SessionTree.DropTarget(rows, 1, DropArea.Tree, from: "work"), "a folder header");
        Assert.AreEqual("home", SessionTree.DropTarget(rows, 3, DropArea.Tree, from: "work"), "a session inside a folder");
        Assert.AreEqual(string.Empty, SessionTree.DropTarget(rows, 0, DropArea.Tree, from: "home"), "a session without a folder");
    }

    [TestMethod]
    public void The_no_folder_bar_takes_a_session_out_of_its_folder()
    {
        IReadOnlyList<SessionTreeRow> rows = SessionTree.Build(Fixture(), Folders, string.Empty, new HashSet<string>());

        Assert.AreEqual(string.Empty, SessionTree.DropTarget(rows, -1, DropArea.NoFolderBar, from: "home"));
        Assert.AreEqual(string.Empty, SessionTree.DropTarget(rows, 2, DropArea.NoFolderBar, from: "home"), "the bar wins over the row under it");
    }

    [TestMethod]
    public void The_tree_keeps_the_order_it_is_given()
    {
        SavedSession[] given = [Session("b"), Session("a")];
        string[] rows = [.. SessionTree.Build(given, [], string.Empty, new HashSet<string>()).Select(row => row.Session!.Name)];
        Assert.AreEqual("b,a", string.Join(',', rows), "no automatic sorting");

        string[] folders = [.. SessionTree.Build([], ["zeta", "alpha"], string.Empty, new HashSet<string>()).Select(row => row.Folder)];
        Assert.AreEqual("zeta,alpha", string.Join(',', folders), "the folders keep the list's order");
    }

    [TestMethod]
    public void First_session()
    {
        Assert.AreEqual("pi", SessionTree.FirstSession(SessionTree.Build(Fixture(), Folders, "pi", new HashSet<string>()))?.Name);
        Assert.IsNull(SessionTree.FirstSession(SessionTree.Build(Fixture(), Folders, "zzz", new HashSet<string>())));
    }
}
