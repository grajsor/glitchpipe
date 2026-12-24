using System.IO;

namespace Ssh.App;

/// <summary>Where the Import panel reads sessions from (PLAN.md 4.3).</summary>
public enum ImportSource
{
    ShhFile,
    SshConfig,
    PuTTY,
    SecureCrt,
}

/// <summary>
/// One session a source offers: what the app would save, the notes on what
/// did not come across, and why it cannot be imported at all (null when it can).
/// </summary>
public sealed record ImportCandidate(SavedSession Session, IReadOnlyList<string> Notes, string? Refusal = null);

/// <summary>What a source offers, notes about the source as a whole, and (an export file only) its encrypted passwords or read file.</summary>
public sealed record ImportResult(
    IReadOnlyList<ImportCandidate> Candidates,
    IReadOnlyList<string> Notes,
    SessionSecrets? Secrets = null,
    SessionExchangeFile? Exchange = null);

/// <summary>
/// A candidate as it would be imported next to the saved sessions: its final
/// name (renamed on a clash), its jump host (following a rename), and whether
/// it can be ticked.
/// </summary>
public sealed record PlannedImport(SavedSession Session, IReadOnlyList<string> Notes, bool CanSelect, bool AlreadySaved);

/// <summary>The first source at the first start that has something to import, and how many sessions it offers.</summary>
public sealed record ImportOffer(ImportSource Source, int Count);

public static class SessionImport
{
    internal static string SettingsNote(IReadOnlyList<string> changed, IReadOnlyList<string> notRead)
    {
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(notRead);
        string[] security = ["agentForwarding", "askBeforeAgentSigns", "serverSetsClipboard"];
        HashSet<string> changedSet = [.. changed];
        List<string> ordered = [.. security.Where(changedSet.Contains)];
        ordered.AddRange(AppSettings.ProfileSettingNames.Where(name => !security.Contains(name) && changedSet.Contains(name)));
        string text;
        if (ordered.Count == 0)
        {
            text = "settings: nothing changes";
        }
        else
        {
            int show = Math.Min(ordered.Count, Math.Max(6, security.Count(changedSet.Contains)));
            string names = string.Join(", ", ordered.Take(show));
            int rest = ordered.Count - show;
            text = rest > 0 ? $"settings: {names} and {rest} more change" : $"settings: {names} change";
        }

        if (notRead.Count > 0)
        {
            text += $" · settings: {string.Join(", ", notRead)} not read · yours kept";
        }

        return text;
    }

    /// <summary>In the order the source picker lists them; <see cref="ImportSource.SshConfig"/> is the default.</summary>
    public static IReadOnlyList<ImportSource> Sources { get; } = [ImportSource.SshConfig, ImportSource.ShhFile, ImportSource.PuTTY, ImportSource.SecureCrt];

    public static string SourceName(ImportSource source) => source switch
    {
        ImportSource.ShhFile => "shh export file",
        ImportSource.PuTTY => "PuTTY",
        ImportSource.SecureCrt => "SecureCRT",
        _ => "~/.ssh/config",
    };

    /// <summary>The folder field's default: the folder for sessions that come without one.</summary>
    public static string DefaultFolder(ImportSource source) => source switch
    {
        ImportSource.ShhFile => string.Empty,
        ImportSource.PuTTY => "putty",
        ImportSource.SecureCrt => "securecrt",
        _ => "ssh config",
    };

    /// <summary>Whether the source is a file or folder the user picks with Browse….</summary>
    public static bool NeedsPath(ImportSource source) => source is ImportSource.ShhFile;

    /// <summary>Whether Browse… is offered: a file source needs it, SecureCRT may read another Config folder.</summary>
    public static bool CanBrowse(ImportSource source) => NeedsPath(source) || BrowsesFolder(source);

    /// <summary>Whether Browse… picks a folder rather than a file.</summary>
    public static bool BrowsesFolder(ImportSource source) => source is ImportSource.SecureCrt;

    /// <summary>The Browse… dialog's filter for a file source.</summary>
    public static string BrowseFilter(ImportSource source) => source switch
    {
        ImportSource.ShhFile => "shh export (*.json)|*.json|All files|*.*",
        _ => "All files|*.*",
    };

    /// <summary>
    /// The first start's offer (PLAN.md 4.3): the first of ~/.ssh/config, PuTTY
    /// and SecureCRT with at least one candidate that can be imported. Pure
    /// reading; a source that throws counts as nothing.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A first start must not fail because one of three external sources did.")]
    public static ImportOffer? FirstOffer()
    {
        foreach (ImportSource source in new[] { ImportSource.SshConfig, ImportSource.PuTTY, ImportSource.SecureCrt })
        {
            try
            {
                ImportResult result = Load(source);
                int count = result.Candidates.Count(candidate => candidate.Refusal is null);
                if (count > 0)
                {
                    return new ImportOffer(source, count);
                }
            }
            catch (Exception)
            {
                // A source that throws counts as nothing.
            }
        }

        return null;
    }

    /// <summary>Reads a source. It never writes to it, and nothing in it runs.</summary>
    public static ImportResult Load(ImportSource source, string? path = null)
    {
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
            case ImportSource.SecureCrt:
                return SecureCrtImport.Load(path);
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
                    Auth = SavedSessionAuth.Key,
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
    /// a name already saved with the same connection is <c>already saved</c>
    /// and cannot be ticked; any other clash (with a saved session or an
    /// earlier candidate) is imported as <c>name (2)</c>, and jump hosts in the
    /// batch follow the rename. The folder is not compared: the same host
    /// imported into another folder is still the same session.
    /// </summary>
    public static IReadOnlyList<PlannedImport> Plan(
        IReadOnlyList<SavedSession> existing,
        IReadOnlyList<ImportCandidate> candidates,
        Func<string, bool>? keyExists = null,
        IDictionary<string, string>? names = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(candidates);
        Func<string, bool> exists = keyExists ?? KeyExists;
        var saved = existing.ToDictionary(session => session.Name, StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(saved.Keys, StringComparer.OrdinalIgnoreCase);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inImport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var planned = new List<(SavedSession Session, List<string> Notes, string? Refusal, bool AlreadySaved)>();

        foreach (ImportCandidate candidate in candidates)
        {
            SavedSession session = candidate.Session.Normalized();
            var notes = new List<string>(candidate.Notes);
            if (candidate.Refusal is not null)
            {
                planned.Add((session, notes, candidate.Refusal, false));
                continue;
            }

            // Also a numbered copy from an earlier import: importing the same
            // file twice must not add "db (3)" next to "db (2)".
            if (existing.FirstOrDefault(other => IsNameOrNumbered(other.Name, session.Name) && SameConnection(other, session)) is { } same)
            {
                var savedNotes = new List<string> { "already saved" };
                if (!string.Equals(same.Name, session.Name, StringComparison.OrdinalIgnoreCase))
                {
                    savedNotes[0] = $"already saved as '{same.Name}'";
                    renamed.TryAdd(session.Name, same.Name);
                    names?.TryAdd(session.Name, same.Name);
                }

                inImport.Add(same.Name);

                planned.Add((session, savedNotes, null, true));
                continue;
            }

            if (session.Name.Length > 0 && taken.Contains(session.Name))
            {
                string name = SavedSession.UniqueName(session.Name, taken.Contains);
                // A jump host named like a saved session means the imported
                // one; a second candidate of a name already in the batch does not.
                if (saved.ContainsKey(session.Name))
                {
                    renamed.TryAdd(session.Name, name);
                }

                notes.Insert(0, $"imported as '{name}'");
                names?.TryAdd(session.Name, name);
                session = session with { Name = name };
            }

            taken.Add(session.Name);
            inImport.Add(session.Name);
            planned.Add((session, notes, null, false));
        }

        // What the store will hold: a jump host must be an ssh session there, saved or imported.
        List<SavedSession> after = [.. existing, .. planned.Where(row => row.Refusal is null && !row.AlreadySaved).Select(row => row.Session)];

        var result = new List<PlannedImport>(planned.Count);
        foreach ((SavedSession plannedSession, List<string> notes, string? refusal, bool alreadySaved) in planned)
        {
            SavedSession session = plannedSession;
            string? reason = refusal;
            if (!alreadySaved && reason is null)
            {
                if (session.Jump.Length > 0 && renamed.TryGetValue(session.Jump, out string? jump))
                {
                    session = session with { Jump = jump };
                }

                // Only a direct session wakes its host (PLAN.md 3.14).
                bool wakes = session.WakeMac.Length > 0 && session.Jump.Length == 0 && session.Proxy.Length == 0;
                if (!SavedSession.TryValidate(session, after, out string error))
                {
                    reason = error;
                }
                else if (wakes && !Wake.IsHostName(session.Host, batch: true))
                {
                    // Whatever the wake program is by the time it connects. Not in
                    // TryValidate: a saved one would make the whole file unreadable.
                    reason = Wake.NoHostName;
                }
                else
                {
                    if (session.Jump.Length > 0 && !inImport.Contains(session.Jump))
                    {
                        notes.Add(saved.ContainsKey(session.Jump)
                            ? $"jump host {session.Jump} not in this import · the saved one is used"
                            : $"jump host {session.Jump} not in this import or saved here");
                    }

                    // What the session does by itself once saved: the preview names
                    // it, since a file from someone else can set any of it (review F018).
                    if (session.Startup)
                    {
                        notes.Add("connects at every start");
                    }

                    if (session.ForwardAgent)
                    {
                        notes.Add(session.ForwardAllAgentKeys ? "forwards every agent key" : "forwards the agent");
                    }

                    if (session.Auth == SavedSessionAuth.Kerberos && session.DelegateKerberos)
                    {
                        notes.Add("delegates the Kerberos ticket");
                    }

                    if (session.LoginCommands.Length > 0 || session.Commands.Length > 0)
                    {
                        notes.Add("runs commands after login");
                    }

                    if (session.Forwards.Length > 0)
                    {
                        notes.Add("opens port forwards");
                    }

                    if (session.Proxy.Length > 0)
                    {
                        notes.Add($"goes through proxy {session.Proxy}");
                    }

                    if (session.X11.Length > 0)
                    {
                        notes.Add("forwards X11");
                    }

                    if (wakes)
                    {
                        notes.Add("wakes a host");
                    }

                    if (session.Protocol == SessionProtocol.Rdp && (session.Rdp.Drives || session.Rdp.Printers || session.Rdp.SmartCards))
                    {
                        notes.Add("shares this PC's drives, printers or smart cards");
                    }

                    if (session.Auth == SavedSessionAuth.Key && session.KeyPath.Length > 0)
                    {
                        switch (Session.KindOfKey(session.KeyPath, out string opened))
                        {
                            case PathKind.Network:
                                notes.Add("key path is on a network share · not checked here");
                                break;

                            case PathKind.Device:
                                notes.Add($"key path not supported: {opened}");
                                break;

                            default:
                                if (!exists(session.KeyPath))
                                {
                                    notes.Add("key not found here");
                                }

                                break;
                        }
                    }
                }
            }

            if (reason is not null)
            {
                notes.Insert(0, reason);
            }

            result.Add(new PlannedImport(session, notes, CanSelect: !alreadySaved && reason is null, alreadySaved));
        }

        return result;
    }

    /// <summary>Host, port, user, auth and key: what makes two sessions connect the same way.</summary>
    public static bool SameConnection(SavedSession a, SavedSession b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
            a.Port == b.Port &&
            string.Equals(a.User, b.User, StringComparison.Ordinal) &&
            a.AskUser == b.AskUser &&
            a.Auth == b.Auth &&
            string.Equals(a.KeyPath, b.KeyPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><paramref name="name"/> itself, or <c>name (n)</c> as <see cref="SavedSession.UniqueName"/> makes it.</summary>
    private static bool IsNameOrNumbered(string candidate, string name)
    {
        if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string stem = name.Length > 55 ? name[..55] : name;
        // Spans, not stem + " (" per pair: a big import compares thousands of
        // candidates against thousands of saved names (vetting H-10).
        return candidate.Length > stem.Length + 3 &&
            candidate.AsSpan(0, stem.Length).Equals(stem, StringComparison.OrdinalIgnoreCase) &&
            candidate.AsSpan(stem.Length, 2).Equals(" (", StringComparison.Ordinal) &&
            candidate.EndsWith(')') &&
            int.TryParse(candidate.AsSpan(stem.Length + 2, candidate.Length - stem.Length - 3),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number) &&
            number >= 2;
    }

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
