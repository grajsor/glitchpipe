using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace Ssh.App;

/// <summary>Where the Import panel reads sessions from (PLAN.md 4.3).</summary>
public enum ImportSource
{
    ShhFile,
    SshConfig,
    PuTTY,
    KiTTY,
    SecureCrt,
    WinScp,
    RdpFiles,
}

/// <summary>
/// One session a source offers: what the app would save, the notes on what
/// did not come across, and why it cannot be imported at all (null when it can).
/// </summary>
public sealed record ImportCandidate(SavedSession Session, IReadOnlyList<string> Notes, string? Refusal = null)
{
    /// <summary>
    /// The source holds whole sessions (an export file), so what is empty in one is meant to be. Any
    /// other source knows only some of the settings: what it does not say is no difference (PLAN.md 4.3).
    /// </summary>
    public bool Whole { get; init; }
}

/// <summary>What a source offers, notes about the source as a whole, and (an export file only) its encrypted passwords or read file.</summary>
public sealed record ImportResult(
    IReadOnlyList<ImportCandidate> Candidates,
    IReadOnlyList<string> Notes,
    SessionSecrets? Secrets = null,
    SessionExchangeFile? Exchange = null);

/// <summary>
/// A candidate as it would be imported next to the saved sessions: its final
/// name (renamed on a clash), its jump host (following a rename), and whether
/// it can be ticked. A new session starts ticked, an <c>already saved</c> one does
/// not: ticking that puts the file's settings over the saved one's. The notes are
/// those for the rows that start ticked; <see cref="SessionImport.NotesNow"/> has them for others.
/// </summary>
public sealed record PlannedImport(SavedSession Session, IReadOnlyList<string> Notes, bool CanSelect, bool AlreadySaved)
{
    /// <summary>What the session does by itself or hands over once saved: a file from someone else can set any of it.</summary>
    public IReadOnlyList<string> Does { get; init; } = [];

    /// <summary>Its name in the file, before a rename.</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>The saved session an <c>already saved</c> row is; null for any other.</summary>
    public SavedSession? Saved { get; init; }

    /// <summary>What the file's version has other than <see cref="Saved"/>, in words; empty when it is the same.</summary>
    public IReadOnlyList<string> Differs { get; init; } = [];

    /// <summary>Its jump host's name in the file.</summary>
    internal string FileJump { get; init; } = string.Empty;

    /// <summary><see cref="ImportCandidate.Whole"/>.</summary>
    internal bool Whole { get; init; }

    /// <summary><see cref="Notes"/> without those about the jump host, which depend on the other rows' ticks.</summary>
    internal IReadOnlyList<string> OwnNotes { get; init; } = [];
}

/// <summary>What an import saves (<see cref="SessionImport.Apply"/>).</summary>
/// <param name="Sessions">All sessions to save, in order: those here, then the new ones.</param>
/// <param name="Added">The new ones, as they are in <paramref name="Sessions"/>.</param>
/// <param name="Replaced">The ones here that took the file's settings, as they are in <paramref name="Sessions"/>.</param>
/// <param name="Kept">The <c>already saved</c> ones that were not ticked, as they are here.</param>
/// <param name="Names">
/// A session's name in the file to its name after the import, for all that are there then. A name that is not
/// in it was not imported: it means the saved session of that name, if there is one.
/// </param>
public sealed record ImportOutcome(
    IReadOnlyList<SavedSession> Sessions,
    IReadOnlyList<SavedSession> Added,
    IReadOnlyList<SavedSession> Replaced,
    IReadOnlyList<SavedSession> Kept,
    IReadOnlyDictionary<string, string> Names)
{
    /// <summary>The rows that are there after the import, each with its session's name then.</summary>
    internal IReadOnlyList<(PlannedImport Row, string Name)> Rows { get; init; } = [];
}

/// <summary>A source that has something to import at the first start, and how many sessions it offers.</summary>
public sealed record ImportOffer(ImportSource Source, int Count)
{
    /// <summary><c>2 in ~/.ssh/config</c>, as the notice and an import's message name it.</summary>
    public string Text => $"{Count} in {SessionImport.SourceName(Source)}";
}

public static class SessionImport
{
    /// <summary>Named first, never cut, and with their new value: what they do goes unseen otherwise (PLAN.md 4.3).</summary>
    private static readonly string[] s_alwaysNamed =
    [
        "agentForwarding",
        "askBeforeAgentSigns",
        "serverSetsClipboard",
        "checkForUpdates",
        "updateInterval",
        "editMultiLinePaste",
        "rightClickPastes",
        "logKeepDays",
    ];

    /// <summary>The lists the user types, which a profile replaces as a whole.</summary>
    private static readonly string[] s_lists = ["renames", "highlightRed", "highlightYellow", "highlightGreen", "highlightCyan"];

    /// <summary>All settings a profile changes, in the order the note names them (its tooltip).</summary>
    internal static IReadOnlyList<string> SettingsOrder(IReadOnlyList<string> changed)
    {
        string[] first = [.. s_alwaysNamed, .. s_lists];
        return [.. first.Where(changed.Contains), .. AppSettings.ProfileSettingNames.Where(name => !first.Contains(name) && changed.Contains(name))];
    }

    /// <summary>What a profile's settings part changes, from <paramref name="before"/> to <paramref name="after"/>.</summary>
    internal static string SettingsNote(
        AppSettings before,
        AppSettings after,
        IReadOnlyList<string> changed,
        IReadOnlyList<string> notRead)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(notRead);
        List<string> parts = [];
        List<string> others = [];
        foreach (string name in SettingsOrder(changed))
        {
            int mine = s_lists.Contains(name) ? ItemsOf(before, name) : 0;
            if (s_alwaysNamed.Contains(name))
            {
                parts.Add($"{name} {ValueOf(after, name)}");
            }
            else if (mine > 0)
            {
                parts.Add($"{name}: {ReplacedBy(mine, ItemsOf(after, name))}");
            }
            else
            {
                others.Add(name);
            }
        }

        const int show = 6;
        if (others.Count > 0)
        {
            string names = string.Join(", ", others.Take(show));
            parts.Add(others.Count > show ? $"{names} and {others.Count - show} more change" : $"{names} change");
        }

        string text = $"settings: {(parts.Count > 0 ? string.Join(" · ", parts) : "nothing changes")}";
        if (notRead.Count > 0)
        {
            text += $" · settings: {string.Join(", ", notRead)} not read · yours kept";
        }

        return text;

        static string ValueOf(AppSettings settings, string name) => name switch
        {
            "agentForwarding" => OnOff(settings.AgentForwarding),
            "askBeforeAgentSigns" => OnOff(settings.AskBeforeAgentSigns),
            "serverSetsClipboard" => OnOff(settings.ServerSetsClipboard),
            "checkForUpdates" => OnOff(settings.CheckForUpdates),
            "editMultiLinePaste" => OnOff(settings.EditMultiLinePaste),
            "rightClickPastes" => OnOff(settings.RightClickPastes),
            "updateInterval" => settings.UpdatesEvery() switch
            {
                CheckEvery.Hour => "every hour",
                CheckEvery.HalfDay => "every 12 hours",
                CheckEvery.Week => "every week",
                CheckEvery.Never => "never",
                _ => "every day",
            },
            _ => settings.LogKeepDays == 0
                ? "0: logs are kept"
                : $"{settings.LogKeepDays}: older logs go to the Recycle Bin",
        };

        static string OnOff(bool on) => on ? "on" : "off";

        static int ItemsOf(AppSettings settings, string name) => name switch
        {
            "renames" => settings.Renames.Count,
            "highlightRed" => Words(settings.HighlightRed),
            "highlightYellow" => Words(settings.HighlightYellow),
            "highlightGreen" => Words(settings.HighlightGreen),
            _ => Words(settings.HighlightCyan),
        };

        static int Words(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>What a profile's keys part changes: it replaces the changed keys here.</summary>
    internal static string KeysNote(AppSettings before, AppSettings after, IReadOnlyList<string> changed, IReadOnlyList<string> notRead)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(notRead);
        return !changed.Contains("keys") ? notRead.Contains("keys") ? "keys: not read · yours kept" : "keys: nothing changes"
            : before.Keys.Count == 0 ? $"keys: {after.Keys.Count} added"
            : $"keys: {ReplacedBy(before.Keys.Count, after.Keys.Count)}";
    }

    /// <summary>What a profile's commands part changes: they are merged by name (<see cref="SavedCommands.WithProfile"/>).</summary>
    internal static string CommandsNote(AppSettings before, AppSettings after, JsonObject incoming, IReadOnlyList<string> notRead)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(notRead);
        if (notRead.Contains("commands"))
        {
            return "commands: not read · yours kept";
        }

        Dictionary<string, string> mine = Named(before.Commands);
        Dictionary<string, string> merged = Named(after.Commands);
        int added = merged.Keys.Count(name => !mine.ContainsKey(name));
        int replaced = mine.Count(command => !string.Equals(merged.GetValueOrDefault(command.Key), command.Value, StringComparison.Ordinal));
        int left = Named(incoming["commands"] is JsonValue text && text.TryGetValue(out string? lines) ? lines : string.Empty)
            .Keys.Count(name => !merged.ContainsKey(name));
        List<string> parts = [];
        if (replaced > 0)
        {
            parts.Add($"{replaced} replaced");
        }

        if (added > 0)
        {
            parts.Add($"{added} added");
        }

        string note = parts.Count == 0 ? "commands: nothing changes" : $"commands: {string.Join(", ", parts)}";
        int stay = mine.Count - replaced;
        if (parts.Count > 0 && stay > 0)
        {
            note += $" · your {(replaced > 0 ? "other " : string.Empty)}{(stay == 1 ? "one stays" : $"{stay} stay")}";
        }

        return left > 0 ? $"{note} · {left} not added: at most {SavedCommands.MaxLines}" : note;

        static Dictionary<string, string> Named(string text) =>
            (SavedCommands.TryParse(text, out IReadOnlyList<SavedCommand> commands, out _) ? commands : [])
                .ToDictionary(command => command.Name, command => command.Text, StringComparer.OrdinalIgnoreCase);
    }

    private static string ReplacedBy(int mine, int theirs) => $"your {mine} {(mine == 1 ? "is" : "are")} replaced by {theirs}";

    /// <summary>In the order the source picker lists them; <see cref="ImportSource.SshConfig"/> is the default.</summary>
    public static IReadOnlyList<ImportSource> Sources { get; } =
    [
        ImportSource.SshConfig, ImportSource.ShhFile, ImportSource.PuTTY, ImportSource.KiTTY,
        ImportSource.SecureCrt, ImportSource.WinScp, ImportSource.RdpFiles,
    ];

    public static string SourceName(ImportSource source) => source switch
    {
        ImportSource.ShhFile => "GlitchPipe export file",
        ImportSource.PuTTY => "PuTTY",
        ImportSource.KiTTY => "KiTTY",
        ImportSource.SecureCrt => "SecureCRT",
        ImportSource.WinScp => "WinSCP",
        ImportSource.RdpFiles => ".rdp files",
        _ => "~/.ssh/config",
    };

    /// <summary>The folder field's default: the folder for sessions that come without one.</summary>
    public static string DefaultFolder(ImportSource source) => source switch
    {
        ImportSource.ShhFile => string.Empty,
        ImportSource.PuTTY => "putty",
        ImportSource.KiTTY => "kitty",
        ImportSource.SecureCrt => "securecrt",
        ImportSource.WinScp => "winscp",
        ImportSource.RdpFiles => "rdp",
        _ => "ssh config",
    };

    /// <summary>Whether there is nothing to read before the user picks a file with Browse….</summary>
    public static bool NeedsPath(ImportSource source) => source is ImportSource.ShhFile or ImportSource.RdpFiles;

    /// <summary>Whether Browse… is offered: a file source needs it, SecureCRT, KiTTY and WinSCP may read another place.</summary>
    public static bool CanBrowse(ImportSource source) => NeedsPath(source) || BrowsesFolder(source) || source is ImportSource.WinScp;

    /// <summary>Whether Browse… picks a folder rather than a file.</summary>
    public static bool BrowsesFolder(ImportSource source) => source is ImportSource.SecureCrt or ImportSource.KiTTY;

    /// <summary>The title of the dialog that picks a folder.</summary>
    public static string BrowseTitle(ImportSource source) => $"{SourceName(source)}{(source is ImportSource.SecureCrt ? " Config" : string.Empty)} folder";

    /// <summary>Whether Browse… takes several files at once.</summary>
    public static bool BrowsesFiles(ImportSource source) => source is ImportSource.RdpFiles;

    /// <summary>The Browse… dialog's filter for a file source.</summary>
    public static string BrowseFilter(ImportSource source) => source switch
    {
        ImportSource.ShhFile => "GlitchPipe export (*.json)|*.json|All files|*.*",
        ImportSource.WinScp => "WinSCP.ini (*.ini)|*.ini|All files|*.*",
        ImportSource.RdpFiles => "Remote Desktop files (*.rdp)|*.rdp|All files|*.*",
        _ => "All files|*.*",
    };

    /// <summary>
    /// The first start's offers (PLAN.md 4.3): every source that needs no picked
    /// file and has at least one candidate that can be imported, the one with the
    /// most first. Pure reading; a source that throws counts as nothing, and so does one that
    /// takes longer than <see cref="OfferWait"/>: a folder on a share that is gone holds up none of the others.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A first start must not fail because an external source did.")]
    public static IReadOnlyList<ImportOffer> Offers()
    {
        Task<ImportOffer>[] scans = [.. Sources.Where(source => !NeedsPath(source)).Select(source => Task.Run(() =>
        {
            try
            {
                return new ImportOffer(source, Load(source).Candidates.Count(candidate => candidate.Refusal is null));
            }
            catch (Exception)
            {
                return new ImportOffer(source, 0);
            }
        }))];
        _ = Task.WaitAll(scans, OfferWait);
        return [.. scans.Where(scan => scan.IsCompletedSuccessfully).Select(scan => scan.Result)
            .Where(offer => offer.Count > 0)
            .OrderByDescending(offer => offer.Count)]; // a stable sort: equals stay in the picker's order
    }

    private static readonly TimeSpan OfferWait = TimeSpan.FromSeconds(3);

    /// <summary>Reads a source, from what Browse… chose if anything. It never writes to it, and nothing in it runs.</summary>
    public static ImportResult Load(ImportSource source, params IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string? path = paths.Count > 0 ? paths[0] : null;
        switch (source)
        {
            case ImportSource.ShhFile:
                ArgumentNullException.ThrowIfNull(path);
                SessionExchangeFile file = SessionExchange.ReadFile(path);
                string exported = file.Exported is { } when ? $"exported {when.ToLocalTime():yyyy-MM-dd HH:mm}" : string.Empty;
                if (file.Sealed is not null)
                {
                    return new ImportResult(
                        [],
                        [.. new[] { exported, "the file is encrypted · enter its passphrase" }.Where(note => note.Length > 0)],
                        null,
                        file);
                }

                string secrets = file.Secrets is null ? "no saved passwords in the file" : "the file has saved passwords, encrypted";
                return new ImportResult(file.Candidates, [.. new[] { exported, secrets }.Where(note => note.Length > 0)], file.Secrets, file);
            case ImportSource.PuTTY:
                return PuttyImport.Load();
            case ImportSource.KiTTY:
                return KittyImport.Load(path);
            case ImportSource.SecureCrt:
                return SecureCrtImport.Load(path);
            case ImportSource.WinScp:
                return WinScpImport.Load(path);
            case ImportSource.RdpFiles:
                return RdpFileImport.Load(paths);
            default:
                string configPath = path ?? SshConfig.ConfiguredPath;
                return File.Exists(configPath)
                    ? FromSshConfig(SshConfig.Load(configPath))
                    : new ImportResult([], ["no ~/.ssh/config found"]);
        }
    }

    public static ImportResult FromSshConfig(SshConfigResult config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new ImportResult(
            config.Hosts.Select(host => new ImportCandidate(
                new SavedSession
                {
                    Name = host.Name,
                    Host = host.HostName,
                    Port = host.Port,
                    User = host.User,
                    Auth = host.Auth,
                    KeyPath = host.IdentityFile,
                    Terminal = TerminalTypes.Default,
                    Jump = host.Jump,
                    Forwards = string.Join('\n', host.Forwards),
                    KeepAlive = host.KeepAlive,
                    Compression = host.Compression,
                    ForwardAgent = host.ForwardAgent,
                    X11 = host.ForwardX11 ? "localhost:0" : string.Empty,
                    Environment = string.Join('\n', host.Environment.Select(pair => $"{pair.Key}={pair.Value}")),
                },
                host.Notes,
                host.Refusal)).ToList(),
            config.Notes);
    }

    /// <summary>
    /// Places <paramref name="candidates"/> next to <paramref name="existing"/>:
    /// a name already saved with the same host, port and user is <c>already saved</c>
    /// and can be ticked only when the file's version differs; any other clash
    /// (with a saved session or an earlier candidate) is imported as
    /// <c>name (2)</c>, and jump hosts in the batch follow the rename. The folder
    /// is not compared: the same host imported into another folder is still the
    /// same session.
    /// </summary>
    public static IReadOnlyList<PlannedImport> Plan(
        IReadOnlyList<SavedSession> existing,
        IReadOnlyList<ImportCandidate> candidates,
        Func<string, bool>? keyExists = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(candidates);
        Func<string, bool> exists = keyExists ?? KeyExists;
        var saved = existing.ToDictionary(session => session.Name, StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(saved.Keys, StringComparer.OrdinalIgnoreCase);
        SavedSession[] read = [.. candidates.Select(candidate => candidate.Session.Normalized())];

        // A new name is none that another session of the file has, or that a jump
        // host here or there means, also a missing one: it would then mean this one.
        var meant = new HashSet<string>(
            [.. read.Select(session => session.Name), .. read.Select(session => session.Jump), .. existing.Select(session => session.Jump)],
            StringComparer.OrdinalIgnoreCase);

        // A source's own words can have a file's text in them.
        string?[] refusals = [.. read.Select((session, i) => candidates[i].Refusal is { } own ? Shown(own) : HiddenIn(session))];
        SavedSession?[] same = MatchSaved(read, candidates, refusals, existing, saved);
        var rows = new List<PlannedImport>(candidates.Count);
        for (int i = 0; i < read.Length; i++)
        {
            SavedSession session = read[i];
            ImportCandidate candidate = candidates[i];
            var row = new PlannedImport(session, [], CanSelect: false, AlreadySaved: false)
            {
                FileName = session.Name,
                FileJump = session.Jump,
                Whole = candidate.Whole,
                OwnNotes = [.. candidate.Notes.Select(Shown)],
            };
            if (refusals[i] is { } refusal)
            {
                // Never saved, only shown: with nothing hidden in it. Its name stays its own.
                taken.Add(session.Name);
                rows.Add(Refused(row with { Session = Visible(session) }, refusal));
                continue;
            }

            if (same[i] is { } here)
            {
                rows.Add(row with { AlreadySaved = true, CanSelect = true, Saved = here });
                continue;
            }

            if (saved.TryGetValue(session.Name, out SavedSession? others) && SameConnection(others, session) && IsAs(others, session, candidate.Whole))
            {
                // Two rows of one name and host, and one of them here: the second is not offered again, unless it differs.
                rows.Add(row with { AlreadySaved = true, Saved = others });
                continue;
            }

            if (session.Name.Length > 0 && taken.Contains(session.Name))
            {
                string name = SavedSession.UniqueName(session.Name, other => taken.Contains(other) || meant.Contains(other));

                // The source may have given it a free name already, which is not the one it gets.
                row = row with
                {
                    Session = session with { Name = name },
                    OwnNotes = [$"imported as '{name}'", .. row.OwnNotes.Where(note => !note.StartsWith("imported as '", StringComparison.Ordinal))],
                };
            }

            taken.Add(row.Session.Name);
            if (session.Protocol != SessionProtocol.Ssh &&
                existing.FirstOrDefault(other => string.Equals(other.Jump, row.Session.Name, StringComparison.OrdinalIgnoreCase)) is { } user)
            {
                // Nothing could be saved with it: that one's jump host must be an ssh session.
                rows.Add(Refused(row, $"{user.Name} here uses this name as its jump host"));
                continue;
            }

            rows.Add(row with { CanSelect = true });
        }

        // What the store will hold: a jump host must be an ssh session there, saved or imported.
        (Dictionary<PlannedImport, SavedSession> planned, Dictionary<string, string> names) = Settle(rows, [.. rows.Where(StartsTicked)], existing, string.Empty);
        List<SavedSession> after = [.. existing, .. rows.Where(StartsTicked).Select(row => planned[row])];
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] is { CanSelect: true } or { AlreadySaved: true })
            {
                PlannedImport row = rows[i] with { Session = rows[i].Session with { Jump = names.GetValueOrDefault(rows[i].FileJump, rows[i].FileJump) } };
                rows[i] = row.AlreadySaved ? PlanSaved(row, after, exists) : PlanNew(row, after, existing, exists);
            }
        }

        IReadOnlyList<IReadOnlyList<string>> notes = NotesNow(rows, [.. rows.Where(StartsTicked)], existing);
        return [.. rows.Select((row, i) => row with { Notes = notes[i] })];

        static bool IsAs(SavedSession here, SavedSession session, bool whole)
        {
            _ = WithSettingsOf(here, WithJumpOf(here, session), whole, out IReadOnlyList<string> differs);
            return differs.Count == 0;
        }
    }

    /// <summary>
    /// The saved session each one of the file already is, or null: that of its name or a numbered copy of it. Each
    /// is one row's, and an identical one comes before one that differs, then the name before a copy.
    /// </summary>
    private static SavedSession?[] MatchSaved(
        SavedSession[] read,
        IReadOnlyList<ImportCandidate> candidates,
        string?[] refusals,
        IReadOnlyList<SavedSession> existing,
        Dictionary<string, SavedSession> saved)
    {
        var same = new SavedSession?[read.Length];
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] stems = [.. read.Select(session => SavedSession.BaseName(session.Name))];
        var inFile = new Dictionary<string, SavedSession>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedSession session in read)
        {
            _ = inFile.TryAdd(session.Name, session);
        }

        foreach (Func<int, SavedSession?> find in new Func<int, SavedSession?>[]
        {
            i => Named(i) is { } own && Identical(own, i) ? own : Numbered(i, identical: true),
            Named,
            i => Numbered(i, identical: false),

            // A source with folders has its names numbered by us (`fw (2)`), and in another order the next time.
            // An export file's number is the session's own name.
            i => saved.TryGetValue(stems[i], out SavedSession? plain) && !matched.Contains(plain.Name) && SameConnection(plain, read[i]) &&
                (!candidates[i].Whole || Identical(plain, i)) ? plain : null,
        })
        {
            for (int i = 0; i < read.Length; i++)
            {
                if (refusals[i] is null && same[i] is null && find(i) is { } here)
                {
                    same[i] = here;
                    matched.Add(here.Name);
                }
            }
        }

        return same;

        SavedSession? Named(int i) =>
            saved.TryGetValue(read[i].Name, out SavedSession? own) && !matched.Contains(own.Name) && SameConnection(own, read[i]) ? own : null;

        SavedSession? Numbered(int i, bool identical) => existing.FirstOrDefault(other =>
            IsNumbered(other.Name, stems[i]) && !matched.Contains(other.Name) && SameConnection(other, read[i]) && (!identical || Identical(other, i)));

        // The jump host may have been renamed as well; what it is now is known only when all rows are matched.
        bool Identical(SavedSession here, int i)
        {
            SavedSession session = WithJumpOf(here, read[i]);
            if (session.Jump == here.Jump && saved.TryGetValue(here.Jump, out SavedSession? mine) && inFile.TryGetValue(read[i].Jump, out SavedSession? theirs) &&
                !SameConnection(mine, theirs))
            {
                return false; // another computer of the same name
            }

            _ = WithSettingsOf(here, session, candidates[i].Whole, out IReadOnlyList<string> differs);
            return differs.Count == 0;
        }
    }

    /// <summary>The file's session with the jump host's name it has here, when that is the same one or a numbered copy.</summary>
    private static SavedSession WithJumpOf(SavedSession here, SavedSession session) =>
        string.Equals(SavedSession.BaseName(here.Jump), SavedSession.BaseName(session.Jump), StringComparison.OrdinalIgnoreCase)
            ? session with { Jump = here.Jump }
            : session;

    private static PlannedImport Refused(PlannedImport row, string reason) => row with { CanSelect = false, OwnNotes = [reason, .. row.OwnNotes] };

    private static bool StartsTicked(PlannedImport row) => row.CanSelect && !row.AlreadySaved;

    /// <summary>A session that is not here yet, with what it does and what is odd about it.</summary>
    private static PlannedImport PlanNew(
        PlannedImport row, IReadOnlyList<SavedSession> after, IReadOnlyList<SavedSession> existing, Func<string, bool> keyExists)
    {
        if (RefusalOf(row.Session, after) is { } refusal)
        {
            return Refused(row, refusal);
        }

        // One here that names a jump host which is gone would go through this one from now on.
        SavedSession[] users = [.. existing.Where(other => string.Equals(other.Jump, row.Session.Name, StringComparison.OrdinalIgnoreCase))];
        string[] takes = users.Length == 0 ? []
            : [$"becomes the jump host of {users[0].Name} here{(users.Length > 1 ? $" and {users.Length - 1} more" : string.Empty)}"];
        return row with { Does = [.. takes, .. DoesOf(row.Session)], OwnNotes = [.. row.OwnNotes, .. KeyNotes(row.Session, keyExists)] };
    }

    private static string[] KeyNotes(SavedSession session, Func<string, bool> keyExists) =>
        session.Auth != SavedSessionAuth.Key || session.KeyPath.Length == 0 ? []
        : Session.KindOfKey(session.KeyPath, out string opened) switch
        {
            PathKind.Network => ["key path is on a network share · not checked here"],
            PathKind.Device => [$"key path not supported: {Shown(opened)}"],
            _ => keyExists(session.KeyPath) ? [] : ["key not found here"],
        };

    /// <summary>One that is here: what the file's version has other than it, and whether that can be taken.</summary>
    private static PlannedImport PlanSaved(PlannedImport row, IReadOnlyList<SavedSession> after, Func<string, bool> keyExists)
    {
        SavedSession here = row.Saved!;
        string note = string.Equals(here.Name, row.FileName, StringComparison.OrdinalIgnoreCase) ? "already saved" : $"already saved as '{here.Name}'";
        SavedSession taken = WithSettingsOf(here, row.Session, row.Whole, out IReadOnlyList<string> differs);
        if (differs.Count == 0)
        {
            return row with { CanSelect = false, OwnNotes = [note] };
        }

        // "another login, another jump host, forwards"; "other forwards" when that comes first or after a "no proxy".
        string[] single = ["login", "key", "jump host", "proxy", "gateway", "terminal type", "font", "x11 display", "log setting"];
        List<string> words = [];
        bool other = true;
        foreach (string word in differs)
        {
            bool none = (word == "jump host" && taken.Jump.Length == 0) || (word == "proxy" && taken.Proxy.Length == 0) ||
                (word == "gateway" && taken.Rdp.Gateway.Length == 0);
            words.Add(none ? $"no {word}" : single.Contains(word) ? $"another {word}" : other ? $"other {word}" : word);
            other = none;
        }

        List<string> notes = [note, $"the {(row.Whole ? "file" : "source")}'s has {string.Join(", ", words)}"];
        if (!row.CanSelect)
        {
            return row with { Differs = differs, OwnNotes = notes }; // another row is that saved session
        }

        if (RefusalOf(taken, after) is { } refusal)
        {
            notes.Add(refusal);
            return row with { CanSelect = false, Differs = differs, OwnNotes = notes };
        }

        if (differs.Contains("key"))
        {
            notes.AddRange(KeyNotes(taken, keyExists));
        }

        return row with { Differs = differs, Does = DoesOf(taken), OwnNotes = notes };
    }

    /// <summary>
    /// What an import of the <paramref name="ticked"/> rows saves, next to the sessions as they are saved now. Only
    /// what is really imported counts: a jump host follows its row's rename when that row is imported or
    /// already saved, and is the saved session of its name otherwise. <paramref name="folder"/> is for
    /// sessions that come without one.
    /// </summary>
    public static ImportOutcome Apply(
        IReadOnlyList<PlannedImport> plan,
        IReadOnlyCollection<PlannedImport> ticked,
        IReadOnlyList<SavedSession> saved,
        string folder = "")
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ticked);
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(folder);
        (Dictionary<PlannedImport, SavedSession> settled, Dictionary<string, string> names) = Settle(plan, ticked, saved, folder);
        var here = new HashSet<string>(saved.Select(session => session.Name), StringComparer.OrdinalIgnoreCase);
        var replaced = new Dictionary<string, SavedSession>(StringComparer.OrdinalIgnoreCase);
        List<string> added = [];
        List<string> kept = [];
        var chosen = new HashSet<PlannedImport>(ticked, ReferenceEqualityComparer.Instance);
        List<SavedSession> imported = [];
        foreach (PlannedImport row in plan)
        {
            if (!settled.TryGetValue(row, out SavedSession? session))
            {
                continue;
            }

            if (!here.Contains(session.Name))
            {
                added.Add(session.Name);
                imported.Add(session);
            }
            else if (chosen.Contains(row) && row.CanSelect)
            {
                replaced[session.Name] = session;
            }
            else
            {
                kept.Add(session.Name);
            }
        }

        IReadOnlyList<SavedSession> sessions = [.. saved.Select(session => replaced.GetValueOrDefault(session.Name, session)), .. imported];

        // The startup tabs here stay first, and the active one stays that (PLAN.md 4.3).
        IReadOnlyList<SavedSession> mine = SavedSessionStore.InStartupOrder(saved);
        IReadOnlyList<SavedSession> theirs = SavedSessionStore.InStartupOrder(imported);
        if (mine.Count > 0 && theirs.Count > 0)
        {
            sessions = SavedSessionStore.WithStartupOrder(
                sessions,
                [.. mine.Concat(theirs).Select(session => session.Name)],
                (SavedSessionStore.ActiveStartup(mine) ?? SavedSessionStore.ActiveStartup(theirs))?.Name);
        }

        var byName = sessions.ToDictionary(session => session.Name, StringComparer.OrdinalIgnoreCase);
        return new ImportOutcome(
            sessions,
            [.. added.Select(name => byName[name])],
            [.. replaced.Keys.Select(name => byName[name])],
            [.. kept.Where(name => !replaced.ContainsKey(name)).Distinct(StringComparer.OrdinalIgnoreCase).Select(name => byName[name])],
            names)
        {
            Rows = [.. plan.Where(settled.ContainsKey).Select(row => (row, settled[row].Name))],
        };
    }

    /// <summary>
    /// Each row's notes when the <paramref name="ticked"/> ones are imported, in the plan's order: the jump host's
    /// is about the rows' ticks. Quick enough for every tick.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> NotesNow(
        IReadOnlyList<PlannedImport> plan,
        IReadOnlyCollection<PlannedImport> ticked,
        IReadOnlyList<SavedSession> saved)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ticked);
        ArgumentNullException.ThrowIfNull(saved);
        (Dictionary<PlannedImport, SavedSession> settled, Dictionary<string, string> names) = Settle(plan, ticked, saved, string.Empty);
        var chosen = new HashSet<PlannedImport>(ticked.Where(row => row.CanSelect), ReferenceEqualityComparer.Instance);
        var after = saved.ToDictionary(session => session.Name, StringComparer.OrdinalIgnoreCase);
        foreach (PlannedImport row in plan.Where(chosen.Contains))
        {
            after[settled[row].Name] = settled[row];
        }

        // The jump hosts alone: a chain is looked up in it by name, step by step.
        var asked = new HashSet<string>(after.Values.Select(session => session.Jump), StringComparer.OrdinalIgnoreCase);
        SavedSession[] hosts = [.. after.Values.Where(session => asked.Contains(session.Name))];
        Dictionary<string, PlannedImport> inFile = ByFileName(plan);
        Dictionary<string, SavedSession> file = AsInFile(plan);
        return [.. plan.Select(row => chosen.Contains(row) ? [.. OwnNotes(row, settled[row]), .. JumpNotes(row, settled[row])] : row.OwnNotes)];

        // The source names its jump host as the file does: say the one it has here, or nothing when that is not here.
        IEnumerable<string> OwnNotes(PlannedImport row, SavedSession session)
        {
            string named = $"goes through jump host {row.FileJump}";
            return row.OwnNotes
                .Where(note => note != named || after.ContainsKey(session.Jump))
                .Select(note => note == named ? $"goes through jump host {session.Jump}" : note);
        }

        IEnumerable<string> JumpNotes(PlannedImport row, SavedSession session)
        {
            if (session.Jump.Length == 0 || row.FileJump.Length == 0)
            {
                yield break; // none, or the saved session's own, which the import leaves as it is
            }

            if (!names.ContainsKey(row.FileJump))
            {
                if (!after.TryGetValue(session.Jump, out SavedSession? jump))
                {
                    yield return $"jump host {session.Jump} not in this import or saved here";
                    yield break;
                }

                yield return $"jump host {session.Jump} not in this import · the saved one is used";
                if (jump.Protocol != SessionProtocol.Ssh)
                {
                    yield return "jump host must be an ssh session";
                    yield break;
                }
            }

            if (OtherWay(row, inFile, names, after, file, way => !chosen.Contains(way)) is { } other)
            {
                yield return $"jump host {other.Saved!.Name} is the saved one here · it goes another way than the file's";
            }

            if (!session.TryAsJump(hosts, out _, out string error))
            {
                yield return error;
            }
        }
    }

    /// <summary>
    /// The first jump host on a row's way in the file that is a saved session here, <paramref name="left"/> as it is, and
    /// goes another way than the file's; null when there is none.
    /// </summary>
    private static PlannedImport? OtherWay(
        PlannedImport row,
        Dictionary<string, PlannedImport> inFile,
        IReadOnlyDictionary<string, string> names,
        Dictionary<string, SavedSession> sessions,
        Dictionary<string, SavedSession> file,
        Func<PlannedImport, bool> left)
    {
        string next = row.FileJump;
        for (int hop = 0; hop < 4 && names.ContainsKey(next) && inFile.TryGetValue(next, out PlannedImport? way); hop++)
        {
            // Only its jump hosts: a proxy of its own is not used on the way (PLAN.md 3.9). And what a source that is not
            // whole does not say is no difference: a jump host that only the one here has.
            if (way.AlreadySaved && left(way) && (way.Whole || way.Differs.Contains("jump host")) && sessions.TryGetValue(way.Saved!.Name, out SavedSession? mine) &&
                (WayOf(file[next] with { Proxy = string.Empty }, file) is { } theirs
                    ? theirs != WayOf(mine with { Proxy = string.Empty }, sessions)
                    : way.Differs.Contains("jump host")))
            {
                return way;
            }

            next = way.FileJump;
        }

        return null;
    }

    /// <summary>The row a name in the file means: the first of it.</summary>
    private static Dictionary<string, PlannedImport> ByFileName(IReadOnlyList<PlannedImport> plan)
    {
        var rows = new Dictionary<string, PlannedImport>(StringComparer.OrdinalIgnoreCase);
        foreach (PlannedImport row in plan)
        {
            _ = rows.TryAdd(row.FileName, row);
        }

        return rows;
    }

    /// <summary>The file's sessions by their names there, with the jump hosts they have there; of two with one name the first.</summary>
    private static Dictionary<string, SavedSession> AsInFile(IReadOnlyList<PlannedImport> plan)
    {
        var sessions = new Dictionary<string, SavedSession>(StringComparer.OrdinalIgnoreCase);
        foreach (PlannedImport row in plan)
        {
            _ = sessions.TryAdd(row.FileName, row.Session with { Name = row.FileName, Jump = row.FileJump });
        }

        return sessions;
    }

    /// <summary>
    /// The computers a session goes through, by their addresses (PLAN.md 2.4), and its own proxy, which the first
    /// connection takes also when that is to a jump host (3.9), or its RD Gateway. Null when one of them is not in <paramref name="sessions"/>.
    /// </summary>
    private static string? WayOf(SavedSession session, Dictionary<string, SavedSession> sessions)
    {
        string way = session.ParsedProxy is { } proxy ? (proxy with { User = string.Empty }).ToString().ToUpperInvariant() + " "
            : session.Rdp.Gateway.Length > 0 ? $"GATEWAY {session.Rdp.GatewayAddress.ToUpperInvariant()} "
            : string.Empty;

        // One more than a chain can have (3.9), so that a loop ends.
        for (int hop = 0; hop < 5 && session.Jump.Length > 0; hop++)
        {
            if (!sessions.TryGetValue(session.Jump, out SavedSession? jump))
            {
                return null;
            }

            session = jump;
            way += string.Create(CultureInfo.InvariantCulture, $"{jump.Host.ToUpperInvariant()}:{jump.Port} ");
        }

        return way;
    }

    /// <summary>
    /// The passwords of a file that an import takes, by their Credential Manager target: those of the sessions it
    /// adds or replaces, of those that were already saved, and of their proxies and gateways. One that is saved here stays:
    /// the caller asks before it writes. <c>Unused</c> counts the file's passwords that belong to none of its
    /// sessions here, ticked or not; <c>LeftOut</c> those whose session here goes another way than the file's:
    /// it can be another computer.
    /// </summary>
    public static (IReadOnlyDictionary<string, string> Passwords, int Unused, int LeftOut) PasswordsFor(
        ImportOutcome outcome,
        IReadOnlyList<PlannedImport> plan,
        IReadOnlyDictionary<string, string> file)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(file);
        SavedSession[] asInFile = [.. plan.Select(row => row.Session with { Name = row.FileName, Jump = row.FileJump })];
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var askedOwn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var leftOut = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var after = outcome.Sessions.ToDictionary(session => session.Name, StringComparer.OrdinalIgnoreCase);
        var kept = new HashSet<string>(outcome.Kept.Select(session => session.Name), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, PlannedImport> rows = ByFileName(plan);
        Dictionary<string, SavedSession> inFile = AsInFile(plan);
        foreach ((PlannedImport row, string name) in outcome.Rows)
        {
            SavedSession session = after[name];
            if (session.Auth == SavedSessionAuth.Password)
            {
                // An ssh session's name for its password does not have the way there, a remote desktop's its first jump host.
                string target = SavedPasswords.CredentialTargetOf(session, outcome.Sessions);
                // By another way the same address can be another computer. When the file lacks a jump host only the names tell.
                bool otherWay = WayOf(row.Session with { Jump = row.FileJump }, inFile) is { } way
                    ? way != WayOf(session, after)
                    : (kept.Contains(name) && (row.Differs.Contains("jump host") || row.Differs.Contains("proxy") || row.Differs.Contains("gateway"))) ||
                        OtherWay(row, rows, outcome.Names, after, inFile, hop => kept.Contains(hop.Saved!.Name)) is not null;
                if (!otherWay)
                {
                    Take(target);
                }

                SavedSession theirs = row.Session with { Name = row.FileName, Jump = row.FileJump };
                string own = SavedPasswords.CredentialTargetOf(theirs, asInFile);
                if ((otherWay || (!taken.ContainsKey(target) && !string.Equals(own, target, StringComparison.OrdinalIgnoreCase))) &&
                    askedOwn.Add(own) && SavedPasswords.FromFile(file, own, asInFile) is not null)
                {
                    leftOut.Add(file.ContainsKey(own) ? own : theirs.RdpCredentialTarget);
                }
            }

            if (SavedPasswords.WayTargetOf(session) is { } onTheWay)
            {
                Take(onTheWay);
            }
        }

        foreach (SavedSession session in asInFile)
        {
            // A file from before 2026-12-24 has a remote desktop's without its jump host.
            used.UnionWith([SavedPasswords.CredentialTargetOf(session, asInFile), session.RdpCredentialTarget]);
            if (SavedPasswords.WayTargetOf(session) is { } onTheWay)
            {
                used.Add(onTheWay);
            }
        }

        used.UnionWith(taken.Keys);
        leftOut.ExceptWith(taken.Keys);
        return (taken, file.Keys.Count(target => !used.Contains(target)), leftOut.Count);

        void Take(string target)
        {
            // Each once: an older file's names are looked for among all its sessions.
            if (asked.Add(target) && SavedPasswords.FromFile(file, target, asInFile) is { } password)
            {
                taken[target] = password;
            }
        }
    }

    /// <summary>
    /// The rows that are there after an import of the <paramref name="ticked"/> ones, as they are then: the new ones
    /// under a free name, the replaced ones, and the already saved ones as they are. And the names they had
    /// in the file.
    /// </summary>
    private static (Dictionary<PlannedImport, SavedSession> Settled, Dictionary<string, string> Names) Settle(
        IReadOnlyList<PlannedImport> plan,
        IReadOnlyCollection<PlannedImport> ticked,
        IReadOnlyList<SavedSession> saved,
        string folder)
    {
        var chosen = new HashSet<PlannedImport>(ticked, ReferenceEqualityComparer.Instance);
        var here = saved.ToDictionary(session => session.Name, StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(here.Keys, StringComparer.OrdinalIgnoreCase);
        var meant = new HashSet<string>(
            [.. plan.Select(row => row.FileName), .. plan.Select(row => row.FileJump), .. saved.Select(session => session.Jump)],
            StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var met = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var there = new List<(PlannedImport Row, SavedSession? Mine, string Name)>();
        foreach (PlannedImport row in plan)
        {
            // Of two rows with one name, a jump host or a layout means the first, also when that is refused.
            bool first = met.Add(row.FileName);
            if (!row.CanSelect && !row.AlreadySaved)
            {
                continue;
            }

            // The saved sessions may have changed since the plan was made.
            SavedSession? mine = row.Saved is { } was && here.TryGetValue(was.Name, out SavedSession? now) && SameConnection(now, row.Session) ? now : null;
            string? name = mine?.Name;
            if (mine is null && row.CanSelect && chosen.Contains(row))
            {
                name = taken.Contains(row.Session.Name)
                    ? SavedSession.UniqueName(row.Session.Name, other => taken.Contains(other) || meant.Contains(other))
                    : row.Session.Name;
                taken.Add(name);
            }

            if (name is not null)
            {
                there.Add((row, mine, name));
                if (first)
                {
                    names[row.FileName] = name;
                }
            }
        }

        var settled = new Dictionary<PlannedImport, SavedSession>(ReferenceEqualityComparer.Instance);
        foreach ((PlannedImport row, SavedSession? mine, string name) in there)
        {
            SavedSession file = row.Session with { Name = name, Jump = names.GetValueOrDefault(row.FileJump, row.FileJump) };
            settled[row] = mine is null
                ? file.Folder.Length > 0 ? file : file with { Folder = folder }
                : row.CanSelect && chosen.Contains(row) ? WithSettingsOf(mine, file, row.Whole, out _) : mine;
        }

        return (settled, names);
    }

    /// <summary>
    /// The settings an import can put over a saved session's, besides its login and key, each with the word a note
    /// has for it. What is not here stays: the name, folder, colour, startup, favourite and own window are the
    /// user's own order, and host, port and user are the same or it is another session (<see cref="SameConnection"/>).
    /// </summary>
    private static readonly (string Word, Func<SavedSession, object?> Of, Func<SavedSession, SavedSession, SavedSession> Take)[] s_settings =
    [
        ("jump host", s => s.Jump.ToUpperInvariant(), (mine, file) => mine with { Jump = file.Jump }),
        ("proxy", s => s.Proxy, (mine, file) => mine with { Proxy = file.Proxy }),
        ("gateway", s => (s.Rdp.GatewayAddress.ToUpperInvariant(), s.Rdp.GatewayUser),
            (mine, file) => mine with { Rdp = mine.Rdp with { Gateway = file.Rdp.Gateway, GatewayUser = file.Rdp.GatewayUser } }),
        ("forwards", s => s.Forwards, (mine, file) => mine with { Forwards = file.Forwards }),
        ("agent forwarding", s => (s.ForwardAgent, s.ForwardAgent && s.ForwardAllAgentKeys),
            (mine, file) => mine with { ForwardAgent = file.ForwardAgent, ForwardAllAgentKeys = file.ForwardAllAgentKeys }),
        ("kerberos delegation", s => s.DelegateKerberos, (mine, file) => mine with { DelegateKerberos = file.DelegateKerberos }),
        ("x11 display", s => s.X11, (mine, file) => mine with { X11 = file.X11 }),
        ("commands after login", s => s.LoginCommands, (mine, file) => mine with { LoginCommands = file.LoginCommands }),
        ("files command", s => s.FilesCommand, (mine, file) => mine with { FilesCommand = file.FilesCommand }),
        ("saved commands", s => s.Commands, (mine, file) => mine with { Commands = file.Commands }),
        ("environment", s => s.Environment, (mine, file) => mine with { Environment = file.Environment }),
        ("log setting", s => s.Log, (mine, file) => mine with { Log = file.Log }),
        ("wake settings", s => (s.WakeMac, s.WakeWait), (mine, file) => mine with { WakeMac = file.WakeMac, WakeWait = file.WakeWait }),
        ("terminal type", s => s.Terminal, (mine, file) => mine with { Terminal = file.Terminal }),
        ("font", s => (s.Font, s.FontSize), (mine, file) => mine with { Font = file.Font, FontSize = file.FontSize }),
        ("terminal colours", s => s.TerminalColours, (mine, file) => mine with { TerminalColours = file.TerminalColours }),
        ("keepalive", s => s.KeepAlive, (mine, file) => mine with { KeepAlive = file.KeepAlive }),
        ("compression", s => s.Compression, (mine, file) => mine with { Compression = file.Compression }),
        ("older algorithms", s => s.OlderAlgorithms, (mine, file) => mine with { OlderAlgorithms = file.OlderAlgorithms }),
        ("sharing", s => (s.Rdp.Clipboard, s.Rdp.Drives, s.Rdp.Printers, s.Rdp.SmartCards),
            (mine, file) => mine with
            {
                Rdp = mine.Rdp with { Clipboard = file.Rdp.Clipboard, Drives = file.Rdp.Drives, Printers = file.Rdp.Printers, SmartCards = file.Rdp.SmartCards },
            }),
        ("sound", s => s.Rdp.Audio, (mine, file) => mine with { Rdp = mine.Rdp with { Audio = file.Rdp.Audio } }),
        ("windows keys", s => (s.Rdp.Keys, s.Rdp.LeaveKeys), (mine, file) => mine with { Rdp = mine.Rdp with { Keys = file.Rdp.Keys, LeaveKeys = file.Rdp.LeaveKeys } }),
    ];

    private static readonly SavedSession s_empty = new();

    /// <summary>
    /// <paramref name="mine"/> with the settings of the file's version, and the words for those that differ. When
    /// the file's is not <paramref name="whole"/>, only what it says counts.
    /// </summary>
    private static SavedSession WithSettingsOf(SavedSession mine, SavedSession file, bool whole, out IReadOnlyList<string> differs)
    {
        List<string> words = [];
        SavedSession result = mine;
        SavedSession here = mine.Normalized();
        if (!whole)
        {
            // Settings no such source has. `here.ForwardAgent &&`: the form keeps `every key` while forwarding is off,
            // and turning that on must not bring it along. The four sharing switches are one setting below, but a source
            // may say only some of them: one with the app's default stays as it is here, like any other setting.
            file = file with
            {
                ForwardAllAgentKeys = here.ForwardAgent && here.ForwardAllAgentKeys,
                Rdp = file.Rdp with
                {
                    LeaveKeys = here.Rdp.LeaveKeys,
                    Clipboard = file.Rdp.Clipboard && here.Rdp.Clipboard,
                    Drives = file.Rdp.Drives || here.Rdp.Drives,
                    Printers = file.Rdp.Printers && here.Rdp.Printers,
                    SmartCards = file.Rdp.SmartCards || here.Rdp.SmartCards,
                    GatewayUser = string.Equals(file.Rdp.GatewayAddress, here.Rdp.GatewayAddress, StringComparison.OrdinalIgnoreCase)
                        ? here.Rdp.GatewayUser : file.Rdp.GatewayUser,
                },
            };
        }

        if (here.Auth != file.Auth)
        {
            // Every source says how it logs in. Only a key login has a key path.
            words.Add("login");
            result = result with { Auth = file.Auth, KeyPath = file.Auth == SavedSessionAuth.Key ? here.KeyPath : string.Empty };
        }

        if (file.Auth == SavedSessionAuth.Key && (whole || file.KeyPath.Length > 0) && !SameKey(here.KeyPath, file.KeyPath))
        {
            words.Add("key");
            result = result with { KeyPath = file.KeyPath };
        }

        foreach ((string word, Func<SavedSession, object?> of, Func<SavedSession, SavedSession, SavedSession> take) in s_settings)
        {
            object? theirs = of(file);
            if (!Equals(of(here), theirs) && (whole || !Equals(of(s_empty), theirs)))
            {
                words.Add(word);
                result = take(result, file);
            }
        }

        differs = words;
        return result;
    }

    private static string? RefusalOf(SavedSession session, IReadOnlyList<SavedSession> after) =>
        !SavedSession.TryValidate(session, after, out string error) ? error

            // Whatever the wake program is by the time it connects. Not in
            // TryValidate: a saved one would make the whole file unreadable.
            : Wakes(session) && !Wake.IsHostName(session.Host, batch: true) ? Wake.NoHostName
            : null;

    /// <summary>Only a direct session wakes its host (PLAN.md 3.14).</summary>
    private static bool Wakes(SavedSession session) => session.WakeMac.Length > 0 && session.IsDirect;

    /// <summary>What the session does by itself or hands over once saved, since a file from someone else can set any of it (review F018).</summary>
    private static List<string> DoesOf(SavedSession session)
    {
        List<string> does = [];
        void Say(bool when, string what)
        {
            if (when)
            {
                does.Add(what);
            }
        }

        Say(session.Startup, "connects at every start");
        Say(session.ForwardAgent, session.ForwardAllAgentKeys ? "forwards every agent key" : "forwards the agent");
        Say(session.Auth == SavedSessionAuth.Kerberos && session.DelegateKerberos, "delegates the Kerberos ticket");
        Say(session.LoginCommands.Length > 0, "runs commands after login");
        Say(session.FilesCommand.Length > 0, "runs a command for its files");
        _ = PortForward.TryParseAll(session.Forwards, out IReadOnlyList<PortForward> forwards, out _);
        Say(forwards.Any(forward => forward.Kind != ForwardKind.Remote && PortForward.IsLoopback(forward.BindHost)), "opens port forwards");
        Say(forwards.Any(forward => forward.Kind != ForwardKind.Remote && !PortForward.IsLoopback(forward.BindHost)), "opens ports here for your network");
        Say(forwards.Any(forward => forward.Kind == ForwardKind.Remote), "opens ports on the server that lead back here");
        Say(session.Proxy.Length > 0, $"goes through proxy {session.Proxy}");
        Say(session.X11.Length > 0, "forwards X11");
        Say(session.Environment.Length > 0, "sets environment variables");
        Say(session.OlderAlgorithms, "allows older algorithms");
        Say(session.Log, "logs to a file");
        Say(Wakes(session), "wakes a host");
        Say(session.Rdp.Gateway.Length > 0, $"goes through the gateway {session.Rdp.Gateway}, {(session.Rdp.GatewayUser.Length > 0 ? "with a login of its own" : "which gets your login")}");
        Say(session.Protocol == SessionProtocol.Rdp && session.Rdp.Drives, "shares this PC's drives");
        Say(session.Protocol == SessionProtocol.Rdp && session.Rdp.SmartCards, "shares smart cards");
        int commands = SavedCommands.TryParse(session.Commands, out IReadOnlyList<SavedCommand> parsed, out _) ? parsed.Count : 0;
        Say(commands > 0, $"brings {commands} saved {(commands == 1 ? "command" : "commands")}");
        return does;
    }

    /// <summary>
    /// Why a session is refused for characters that do not show or turn the direction of the text: with one, a name
    /// or a host reads as another. Not in TryValidate, for the reason a wake host is not.
    /// </summary>
    private static string? HiddenIn(SavedSession session)
    {
        foreach ((string what, string value) in new[]
        {
            ("name", session.Name), ("folder", session.Folder), ("host", session.Host),
            ("user", session.User), ("jump host", session.Jump), ("proxy", session.Proxy),
            ("gateway", session.Rdp.Gateway), ("gateway user", session.Rdp.GatewayUser),
        })
        {
            if (HasHidden(value))
            {
                string shown = Shown(value);
                return $"{what} has characters that do not show or turn the text around: {(shown.Length > 80 ? shown[..80] + "…" : shown)}";
            }
        }

        return null;
    }

    private static SavedSession Visible(SavedSession session) => session with
    {
        Name = Shown(session.Name),
        Folder = Shown(session.Folder),
        Host = Shown(session.Host),
        User = Shown(session.User),
        Jump = Shown(session.Jump),
        Proxy = Shown(session.Proxy),
        Rdp = session.Rdp with { Gateway = Shown(session.Rdp.Gateway), GatewayUser = Shown(session.Rdp.GatewayUser) },
        KeyPath = Shown(session.KeyPath),
    };

    /// <summary>The text with each character that does not show, or that turns its direction, as <c>\uXXXX</c>.</summary>
    internal static string Shown(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!HasHidden(text))
        {
            return text;
        }

        var shown = new StringBuilder(text.Length + 16);
        foreach (Rune rune in text.EnumerateRunes())
        {
            foreach (char part in rune.ToString())
            {
                _ = IsHidden(rune) ? shown.Append("\\u").Append(((int)part).ToString("X4", CultureInfo.InvariantCulture)) : shown.Append(part);
            }
        }

        return shown.ToString();
    }

    /// <summary>
    /// Not a joiner or one variation selector after a letter or sign beyond ASCII, a joiner after that selector, nor the
    /// selector of a keycap (<c>1</c>, U+FE0F, U+20E3): emoji and some scripts are written with them.
    /// </summary>
    private static bool HasHidden(string value)
    {
        bool joins = false;
        bool selected = false;
        foreach (Rune rune in value.Replace("\uFE0F\u20E3", "\u20E3", StringComparison.Ordinal).EnumerateRunes())
        {
            bool selector = IsVariation(rune);
            if (IsHidden(rune) && !(joins && (rune.Value is 0x200C or 0x200D || (selector && !selected))))
            {
                return true;
            }

            joins = selector ? joins : !rune.IsAscii && !IsHidden(rune);
            selected = selector;
        }

        return false;
    }

    /// <summary>Control and format characters, the line separators, and the letters and signs drawn as nothing.</summary>
    private static bool IsHidden(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
        rune.Value is 0x034F or 0x115F or 0x1160 or 0x2800 or 0x3164 or 0xFFA0 ||
        IsVariation(rune);

    /// <summary>The variation selectors: they choose how the character before them is drawn.</summary>
    private static bool IsVariation(Rune rune) =>
        rune.Value is (>= 0x180B and <= 0x180D) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);

    /// <summary>
    /// Host, port, user and protocol: two sessions for the same login on the same computer. How they log in is a
    /// difference like any other setting (PLAN.md 4.3).
    /// </summary>
    public static bool SameConnection(SavedSession a, SavedSession b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
            a.Port == b.Port &&
            string.Equals(a.User, b.User, StringComparison.Ordinal) &&
            a.AskUser == b.AskUser &&
            a.Protocol == b.Protocol;
    }

    /// <summary>
    /// The same file, by the text alone: <c>~/.ssh/id</c> is also its full path, with either slash. An import keeps
    /// a path as it is written, and earlier ones saved it in full (PLAN.md 4.3).
    /// </summary>
    private static bool SameKey(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
            (a.Length > 0 && b.Length > 0 && string.Equals(Resolved(a), Resolved(b), StringComparison.OrdinalIgnoreCase));

        static string Resolved(string path)
        {
            try
            {
                return Session.ResolveKeyPath(path).Replace('/', '\\');
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                return path;
            }
        }
    }

    /// <summary><c>stem (n)</c>, as <see cref="SavedSession.UniqueName"/> makes it of a <see cref="SavedSession.BaseName"/>.</summary>
    private static bool IsNumbered(string candidate, string stem) =>
        // Spans, not stem + " (" per pair: a big import compares thousands of
        // candidates against thousands of saved names (vetting H-10).
        candidate.Length > stem.Length + 3 &&
        candidate.AsSpan(0, stem.Length).Equals(stem, StringComparison.OrdinalIgnoreCase) &&
        candidate.AsSpan(stem.Length, 2).Equals(" (", StringComparison.Ordinal) &&
        candidate.EndsWith(')') &&
        int.TryParse(candidate.AsSpan(stem.Length + 2, candidate.Length - stem.Length - 3), NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
        number >= 2;

    private static bool KeyExists(string keyPath)
    {
        try
        {
            return File.Exists(Session.ResolveKeyPath(keyPath));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
