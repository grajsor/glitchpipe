using System.Globalization;
using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>What the command line needs from the file tab; a plain object in the tests.</summary>
public interface IFileDesk
{
    LocalFiles Here { get; }

    RemoteFiles Server { get; }

    /// <summary>The pane's own folder, never a copy of it.</summary>
    string HereFolder { get; }

    string ServerFolder { get; }

    /// <summary>Why it could not, or null.</summary>
    Task<string?> GoHereAsync(string folder, CancellationToken cancellationToken);

    Task<string?> GoServerAsync(string folder, CancellationToken cancellationToken);

    Task<CopyReport> CopyAsync(IReadOnlyList<CopyItem> items);

    Task ChangedAsync(bool server);

    void Print(string text);

    void Clear();

    void CloseTab();
}

/// <summary>What Tab offers: the range to replace, the text, and the choices if several fit.</summary>
public sealed record Completion(int Start, int Length, string Text, IReadOnlyList<string> Choices)
{
    /// <summary>The closing quote of an unfinished word, which goes behind the cursor.</summary>
    public string After { get; init; } = string.Empty;
}

/// <summary>These are <c>sftp</c>'s commands (PLAN.md 7.1).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1031:Do not catch general exception types",
    Justification = "RunAsync never throws: a failed command prints its reason.")]
public sealed class FileCommands(IFileDesk desk)
{
    private bool _stopped;

    /// <summary>Held only to read or swap the channels, never across an open or a dispose.</summary>
    private readonly Lock _channelGate = new();

    /// <summary>Every server command and Tab completion share this channel.</summary>
    private SftpClient? _command;

    /// <summary>The channel Tab asks on. A given-up Tab may still be waiting there, so later requests take another one.</summary>
    private SftpClient? _tabChannel;

    /// <summary>Set when the tab closes; no channel is opened after that.</summary>
    private bool _closed;

    internal Func<SftpClient> OpenChannel { get; init; } = () => desk.Server.OpenCopyChannel();

    /// <summary>Where the names after a command are.</summary>
    private enum Names
    {
        None,
        Server,
        Here,
        ServerThenHere,
        HereThenServer,
    }

    /// <summary>A command as typed, to be run.</summary>
    private sealed record Call(string Line, FileWord[] Args, int Columns, CancellationToken Stop);

    /// <summary>All there is to know about one command. <paramref name="UsesServer"/>: stopped or failed, it leaves its channel in doubt.</summary>
    private sealed record Command(string Name, bool UsesServer, Names Names, Func<FileCommands, Call, Task> Run)
    {
        /// <summary>Other names for it, which Tab does not offer.</summary>
        public string[] Also { get; init; } = [];

        /// <summary>The letters it takes after a <c>-</c>. Null: a word with a <c>-</c> is a name, as any other.</summary>
        public string? Options { get; init; }

        /// <summary>How many names it takes, and what is said about more; null for any number.</summary>
        public (int Count, string Else)? Most { get; init; }

        /// <summary>The side it changes, whose panes are read again after it: true the server, false this PC, null neither.</summary>
        public bool? Changes { get; init; }

        /// <summary>Its line in the help, which may name the commands after it too.</summary>
        public string? Help { get; init; }

        /// <summary>The side of its name number <paramref name="index"/>: true the server, false this PC, null for no name.</summary>
        public bool? SideOf(int index) => (Names, index) switch
        {
            (Names.Server, _) or (Names.ServerThenHere, 0) or (Names.HereThenServer, 1) => true,
            (Names.Here, _) or (Names.ServerThenHere, 1) or (Names.HereThenServer, 0) => false,
            _ => null,
        };
    }

    /// <summary>In the order of the help. A new command is one entry here and its method.</summary>
    private static readonly Command[] Commands =
    [
        new("ls", true, Names.Server, (on, call) => on.ListAsync(server: true, call.Args, call.Columns, showHidden: false, call.Stop))
        {
            Options = "la",
            Help = "ls [-l] [-a] [R…] · list the server's folder",
        },
        new("lls", false, Names.Here, (on, call) => on.ListAsync(server: false, call.Args, call.Columns, showHidden: true, call.Stop))
        {
            Options = "la",
            Help = "lls [-l] [L…] · list this PC's folder",
        },
        new("cd", true, Names.Server, (on, call) => on.ChangeFolderAsync(server: true, call.Args, call.Stop))
        {
            Most = (1, "one folder · quote a name with a blank"),
            Help = "cd [R] · lcd [L] · move a pane; no folder is the home folder",
        },
        new("lcd", false, Names.Here, (on, call) => on.ChangeFolderAsync(server: false, call.Args, call.Stop))
        {
            Most = (1, "one folder · quote a name with a blank"),
        },
        new("pwd", false, Names.None, (on, _) => on.Print(FileWords.Visible(on.ServerFolder))) { Help = "pwd · lpwd · a pane's folder" },
        new("lpwd", false, Names.None, (on, _) => on.Print(FileWords.Visible(on.HereFolder))),
        new("get", true, Names.ServerThenHere, (on, call) => on.GetAsync(call.Args, call.Stop))
        {
            Options = "r",
            Most = (2, "one name and where to put it · mget copies several"),
            Help = "get [-r] R [L] · put [-r] L [R] · copy one",
        },
        new("put", true, Names.HereThenServer, (on, call) => on.PutAsync(call.Args, call.Stop))
        {
            Options = "r",
            Most = (2, "one name and where to put it · mput copies several"),
        },
        new("mget", true, Names.Server, (on, call) => on.MultiCopyAsync(server: true, call.Args, call.Stop))
        {
            Options = "r",
            Help = "mget [-r] R… · mput [-r] L… · copy into the other pane's folder",
        },
        new("mput", true, Names.Here, (on, call) => on.MultiCopyAsync(server: false, call.Args, call.Stop)) { Options = "r" },
        new("rm", true, Names.Server, (on, call) => on.RemoveAsync(call.Args, call.Stop))
        {
            Options = "r",
            Changes = true,
            Help = "rm [-r] R… · delete at once; a link is deleted, never followed",
        },
        new("rmdir", true, Names.Server, (on, call) => on.RemoveFolderAsync(call.Args, call.Stop))
        {
            Options = string.Empty,
            Changes = true,
            Help = "rmdir R · mkdir R · lmkdir L · rename R R · chmod <mode> R…",
        },
        new("mkdir", true, Names.Server, (on, call) => on.MakeFolderAsync(server: true, call.Args, call.Stop)) { Options = string.Empty, Changes = true },
        new("lmkdir", false, Names.Here, (on, call) => on.MakeFolderAsync(server: false, call.Args, call.Stop)) { Options = string.Empty, Changes = false },
        new("rename", true, Names.Server, (on, call) => on.RenameAsync(call.Args, call.Stop))
        {
            Most = (2, "two names · quote a name with a blank"),
            Changes = true,
        },
        new("chmod", true, Names.Server, (on, call) => on.ChangeModeAsync(call.Args, call.Stop)) { Changes = true },
        new("chown", true, Names.Server, (on, call) => on.ChangeOwnerAsync(group: false, call.Args, call.Stop))
        {
            Changes = true,
            Help = "chown <number> R… · chgrp <number> R… · ln -s <target> R",
        },
        new("chgrp", true, Names.Server, (on, call) => on.ChangeOwnerAsync(group: true, call.Args, call.Stop)) { Changes = true },
        new("ln", true, Names.Server, (on, call) => on.LinkAsync(call.Line, call.Args, call.Stop))
        {
            Options = "s",
            Most = (2, "-s <target> <name> · quote a name with a blank"),
            Changes = true,
        },
        new("clear", false, Names.None, (on, _) => on.Do(desk => desk.Clear())) { Help = "clear · help · exit" },
        new("help", false, Names.None, (on, _) => on.Do(PrintHelp)) { Also = ["?"] },
        new("exit", false, Names.None, (on, _) => on.Do(desk => desk.CloseTab())) { Also = ["quit", "bye"] },
    ];

    private static readonly Dictionary<string, Command> s_byName =
        Commands.SelectMany(command => command.Also.Prepend(command.Name), (command, name) => (command, name)).ToDictionary(pair => pair.name, pair => pair.command, StringComparer.Ordinal);

    private static Command? Known(string name) => s_byName.GetValueOrDefault(name);

    /// <summary>
    /// The panes' folders as the running command started, so that it does not follow a moving pane. Null between
    /// commands, when the live folders are used.
    /// </summary>
    private string? _serverFolder;
    private string? _hereFolder;

    /// <summary>
    /// This command's readings of local folders, by resolved path, so every word of it uses one listing. Null between
    /// commands, when the next command reads again.
    /// </summary>
    private Dictionary<string, IReadOnlyList<FileEntry>>? _hereListings;

    private string ServerFolder => _serverFolder ?? desk.ServerFolder;

    private string HereFolder => _hereFolder ?? desk.HereFolder;

    public async Task RunAsync(string line, int columns, CancellationToken stop)
    {
        IReadOnlyList<FileWord> words = FileWords.Split(line);
        if (words.Count == 0)
        {
            return;
        }

        if ((Refusal(line, words) ?? NotWhole(words)) is { } refusal)
        {
            desk.Print(FileWords.Visible(refusal));
            return;
        }

        _serverFolder = desk.ServerFolder;
        _hereFolder = desk.HereFolder;
        _hereListings = new Dictionary<string, IReadOnlyList<FileEntry>>(StringComparer.OrdinalIgnoreCase);

        _stopped = false;
        Command? command = Known(words[0].Text);
        bool usesServer = command is { UsesServer: true };
        try
        {
            if (command is null)
            {
                Say(words[0].Text, "no such command · help lists them");
            }
            else
            {
                await command.Run(this, new Call(line, [.. words.Skip(1)], columns, stop)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // A stopped command can leave a handle open, so the channel is dropped.
            DropIf(usesServer);
            StopOnce();
        }
        catch (Exception ex)
        {
            if (stop.IsCancellationRequested)
            {
                DropIf(usesServer);
                StopOnce();
            }
            else
            {
                if (usesServer && (IsGone(ex) || ex is SshOperationTimeoutException or TimeoutException))
                {
                    // The channel is lost or its sftp-server stopped answering: the next command opens a new one.
                    Drop();
                }

                desk.Print(usesServer && IsGone(ex) && !Session.EndsChannel(ex) ? "connection lost" : OneLine(ex.Message));
            }
        }
        finally
        {
            _serverFolder = null;
            _hereFolder = null;
            _hereListings = null;
            if (command?.Changes is { } serverSide)
            {
                await ReadAgainAsync(serverSide).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadAgainAsync(bool server)
    {
        try
        {
            await desk.ChangedAsync(server).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The tab is closing.
        }
    }

    /// <summary>
    /// Why the line is refused before any of it runs, or null: it would delete, overwrite or change something other
    /// than it says (PLAN.md 7.1).
    /// </summary>
    internal static string? Refusal(string line, IReadOnlyList<FileWord> words)
    {
        foreach (FileWord word in words)
        {
            if (FileWords.ShellSign(word) is { } sign)
            {
                return $"one command a line · quote a name with {sign}";
            }
        }

        // A quote opened at the word's start is a name still being typed, as Tab leaves a folder: allowed.
        if (words[^1] is { Open: true, Bare.Length: > 1 } unclosed)
        {
            char mark = unclosed.Bare[^1];
            string? whole = unclosed.Bare.AsSpan(0, unclosed.Bare.Length - 1).IndexOfAny('"', '\'') < 0
                ? FileWords.Quote(line[unclosed.Start..].TrimEnd())
                : null;
            return $"quote a name with a {mark}{(whole is null ? string.Empty : ": " + whole)}";
        }

        Command? command = Known(words[0].Text);
        FileWord[] names = [.. words.Skip(1).Where(word => !IsOptionOf(command, word))];

        // put and mput: they copy from this PC, and a folder only with -r.
        bool takesNoFolder = command is { UsesServer: true } && command.SideOf(0) == false &&
            !words.Any(word => IsOptionOf(command, word) && word.Text.Contains('r', StringComparison.Ordinal));
        for (int i = 0; i < names.Length; i++)
        {
            if (command?.SideOf(i) is { } server && EndsInEscape(line, names[i]) &&
                (server || (takesNoFolder && names[i].Text.AsSpan(0, names[i].Text.Length - 1).IndexOfAny('\\', '/', ':') < 0)))
            {
                return Unescaped(line, words, names[i]);
            }
        }

        if (command?.Most is { } most && names.Length > most.Count)
        {
            return $"{command.Name}: {most.Else}";
        }

        // An empty name would later mean the root or home folder, and so would blanks on this PC. A server name can be
        // all blanks.
        return names.Where((word, i) => command?.SideOf(i) is { } server &&
                (word.Text.Length == 0 || (!server && string.IsNullOrWhiteSpace(word.Text)))).FirstOrDefault() is { } nothing
            ? $"\"{nothing.Text}\": nothing matches"
            : null;
    }

    /// <summary>Why a path on this PC is refused that does not say where it is, such as <c>D:sub</c>; else null.</summary>
    private string? NotWhole(IReadOnlyList<FileWord> words)
    {
        Command? command = Known(words[0].Text);
        return words.Skip(1).Where(word => !IsOptionOf(command, word))
            .Where((word, i) => command?.SideOf(i) == false && LocalFiles.LacksDrive(word.Text, HereFolder))
            .Select(word => $"{word.Text}: {LocalFiles.NotWhole}")
            .FirstOrDefault();
    }

    /// <summary>True for a shell's <c>\</c> before a blank. Here the word ends at the blank, and the rest would be another name.</summary>
    private static bool EndsInEscape(string line, FileWord word) =>
        word.Bare.EndsWith('\\') && word.End < line.Length;

    /// <summary>The message showing the name the user meant: the words a shell would read as one.</summary>
    private static string Unescaped(string line, IReadOnlyList<FileWord> words, FileWord first)
    {
        var name = new System.Text.StringBuilder();
        bool goesOn = true;
        foreach (FileWord word in words.SkipWhile(word => word != first))
        {
            if (!goesOn)
            {
                break;
            }

            goesOn = EndsInEscape(line, word);
            _ = goesOn ? name.Append(word.Text.AsSpan(0, word.Text.Length - 1)).Append(' ') : name.Append(word.Text);
        }

        return FileWords.Quote(name.ToString()) is { } quoted
            ? $"quote a name with a blank: {quoted}"
            : "quote a name with a blank";
    }

    /// <summary>
    /// Opened on first use and kept, as a new one costs a round trip and, on OpenSSH, a new sftp-server process. It is
    /// replaced if it disconnected or a given-up Tab is still on it.
    /// </summary>
    private SftpClient Channel()
    {
        SftpClient? stale;
        lock (_channelGate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_command is { IsConnected: true } open && open != _tabChannel)
            {
                return open;
            }

            stale = _command;
            _command = null;
        }

        DisposeQuietly(stale);
        SftpClient opened = OpenChannel();
        SftpClient? loser;
        SftpClient? result;
        lock (_channelGate)
        {
            if (_closed)
            {
                loser = opened;
                result = null;
            }
            else if (_command is { IsConnected: true } winner)
            {
                loser = opened;
                result = winner;
            }
            else
            {
                loser = _command;
                _command = opened;
                result = opened;
            }
        }

        DisposeQuietly(loser);
        ObjectDisposedException.ThrowIf(result is null, this);
        return result;
    }

    /// <summary>No channel is opened after this.</summary>
    public void Close()
    {
        SftpClient? channel;
        lock (_channelGate)
        {
            _closed = true;
            channel = _command;
            _command = null;
        }

        if (channel is not null)
        {
            _ = Task.Run(() => DisposeQuietly(channel));
        }
    }

    private void DropIf(bool usesServer)
    {
        if (usesServer)
        {
            Drop();
        }
    }

    /// <summary>The connection is lost or the channel is in doubt: the next use opens a new one.</summary>
    private void Drop()
    {
        SftpClient? channel;
        lock (_channelGate)
        {
            channel = _command;
            _command = null;
        }

        DisposeQuietly(channel);
    }

    private static void DisposeQuietly(SftpClient? channel)
    {
        try
        {
            channel?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A dead channel is already gone.
        }
    }

    private void StopOnce()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        desk.Print("stopped");
    }

    /// <summary>
    /// <paramref name="stop"/> gives the completion up; it then runs on, unawaited, until the server has answered the
    /// last question.
    /// </summary>
    public async Task<Completion?> CompleteAsync(string line, int cursor, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(line);
        List<FileWord> words = [.. FileWords.Split(line)];
        FileWord? word = null;
        foreach (FileWord candidate in words)
        {
            if (candidate.Start <= cursor && cursor <= candidate.End)
            {
                word = candidate;
                break;
            }

            if (candidate.Start > cursor)
            {
                break;
            }
        }

        // Only an unquoted word, or one quoted from its first character, is completed. Inside quotes the other kind is
        // an ordinary letter.
        string quote = word is not null && cursor > word.Start && line[word.Start] is '"' or '\'' ? line[word.Start].ToString() : string.Empty;
        if (word is not null && cursor > word.Start && line.AsSpan(word.Start + 1, cursor - word.Start - 1).IndexOfAny(quote.Length > 0 ? quote : "\"'") >= 0)
        {
            return null;
        }

        // The closing quote right after the cursor is replaced too, or a second one would stay behind.
        int end = quote.Length > 0 && cursor < line.Length && line[cursor] == quote[0] ? cursor + 1 : cursor;

        // A closing quote goes behind the cursor if one was there before, or if the line goes on there.
        bool closes = end > cursor || !string.IsNullOrWhiteSpace(line[end..]);

        // When the quotes close further on, the new text keeps the opening quote, or the closing one would open new
        // quotes.
        bool within = quote.Length > 0 && end == cursor && cursor < word!.End;

        // With the cursor before a word's first letter, a new name goes in front of the word.
        bool before = word is not null && cursor == word.Start;
        if (before)
        {
            word = null;
        }

        int index = words.Count(other => other.End < cursor);
        string prefix = word is null
            ? string.Empty
            : line[(word.Start + quote.Length)..cursor];
        if (index == 0)
        {
            Completion? found = CompleteCommands(prefix, word?.Start ?? cursor, end);
            return within && found is { Choices.Count: 0 } ? null : found;
        }

        Command? command = Known(words[0].Text);
        int position = index - 1 - words.Take(index).Skip(1).Count(other => IsOptionOf(command, other));
        if (command?.SideOf(position) is not { } server)
        {
            return null;
        }

        string folder;
        try
        {
            folder = server
                ? LiteralPath(PathFolder(prefix, server: true))
                : await desk.Here.ResolveAsync(PathFolder(prefix, server: false), HereFolder).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException or ArgumentException)
        {
            return null;
        }

        string part = PathName(prefix, server);
        string folderPart = prefix[..(prefix.Length - part.Length)];
        int replaceStart = word?.Start ?? cursor;
        IReadOnlyList<string> names = server
            ? await AskForTabAsync(channel => RemoteNamesAsync(channel, folder, stop), stop).ConfigureAwait(false)
            : (await desk.Here.ListAsync(folder, stop).ConfigureAwait(false)).Select(entry => entry.Name).ToList();
        var matches = names
            .Where(name => name.StartsWith(part, server ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            .Where(name => FileWords.Quote(folderPart + name) is not null)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        if (matches.Count == 1)
        {
            bool isFolder;
            if (server)
            {
                isFolder = await AskForTabAsync(channel => IsServerFolderAsync(channel, JoinRemote(folder, matches[0]), CancellationToken.None), stop).ConfigureAwait(false);
            }
            else
            {
                isFolder = Directory.Exists(Path.Combine(folder, matches[0]));
            }

            string name = Pointed(folderPart + matches[0]);
            if (within)
            {
                return InQuotes(name) is { } opened
                    ? new Completion(replaceStart, end - replaceStart, isFolder ? opened + (server ? "/" : "\\") : opened, [])
                    : null;
            }

            // A folder is left open for what is in it, but not where the next word begins.
            string text = CompleteOne(name, isFolder && !before, server);
            if (!before && end < line.Length && line[end] is not (' ' or '\t'))
            {
                // The word goes on behind the cursor. A blank here would turn rm "one file"/* into deleting what is in
                // the root.
                text = text.TrimEnd(' ');
            }

            return new Completion(replaceStart, end - replaceStart, text, []) { After = closes && isFolder && !before && text[0] is '"' or '\'' ? text[..1] : string.Empty };
        }

        string common = Common(matches, ignoreCase: !server);
        if (common.Length > part.Length || folderPart + common == "~")
        {
            string begun = Pointed(folderPart + common);
            if (begun == "~")
            {
                begun = "./~"; // written as Quote writes it, because a / may be typed next
            }

            string? text = within ? InQuotes(begun)
                : quote.Length > 0 && !begun.Contains(quote, StringComparison.Ordinal) ? quote + begun
                : FileWords.Quote(begun) is { } whole && whole != begun ? whole[..^1]
                : begun;
            return text is null ? null : new Completion(replaceStart, end - replaceStart, text, []) { After = closes && !within && text[0] is '"' or '\'' ? text[..1] : string.Empty };
        }

        return new Completion(replaceStart, 0, string.Empty, matches);

        // A link target keeps a quoted ~ as it is (LinkAsync), so inside quotes the home folder is written out.
        string Pointed(string path) =>
            command.Name == "ln" && position == 0 && path.StartsWith("~/", StringComparison.Ordinal) && (quote.Length > 0 || FileWords.Quote(path) != path)
                ? HomePath(path)
                : path;

        // Null if the name contains the word's own quote, which would end the quotes early.
        string? InQuotes(string name) => name.Contains(quote, StringComparison.Ordinal) ? null : quote + (name == "~" ? "./~" : name);
    }

    /// <summary>One question of Tab's to the server, on the channel the commands use too.</summary>
    private async Task<T> AskForTabAsync<T>(Func<SftpClient, Task<T>> ask, CancellationToken stop)
    {
        SftpClient channel = Channel();
        lock (_channelGate)
        {
            // If Tab has given up by now, the channel may already belong to the next command.
            stop.ThrowIfCancellationRequested();
            _tabChannel = channel;
        }

        SftpClient? answered = channel;
        try
        {
            return await ask(channel).ConfigureAwait(false);
        }
        catch (SshOperationTimeoutException)
        {
            answered = null; // the server may still be working, so the channel stays Tab's
            throw;
        }
        finally
        {
            lock (_channelGate)
            {
                if (_tabChannel == answered)
                {
                    _tabChannel = null;
                }
            }
        }
    }

    private static Completion? CompleteCommands(string prefix, int start, int end)
    {
        var matches = Commands.Select(command => command.Name)
            .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        if (matches.Count == 1)
        {
            return new Completion(start, end - start, matches[0] + " ", []);
        }

        string common = Common(matches, ignoreCase: true);
        return common.Length > prefix.Length
            ? new Completion(start, end - start, common, [])
            : new Completion(start, 0, string.Empty, matches);
    }

    private async Task ListAsync(bool server, FileWord[] args, int columns, bool showHidden, CancellationToken stop)
    {
        if (!TryFlags(server ? "ls" : "lls", args, out string flags, out FileWord[] paths))
        {
            return;
        }

        bool longFormat = flags.Contains('l');
        bool all = showHidden || flags.Contains('a');

        if (paths.Length == 0)
        {
            await ListFolderAsync(server, server ? ServerFolder : HereFolder, longFormat, all, columns, stop).ConfigureAwait(false);
            return;
        }

        foreach (FileWord word in paths)
        {
            stop.ThrowIfCancellationRequested();
            if (server)
            {
                SftpClient channel = Channel();
                var items = await ExpandRemoteAsync(word, channel, stop).ConfigureAwait(false);
                if (items.Count == 0)
                {
                    Say(word.Text, "nothing matches");
                    continue;
                }

                if (items.Count == 1 && !FileWords.HasWildcard(word) &&
                    await IsServerFolderAsync(channel, items[0].Path, stop).ConfigureAwait(false))
                {
                    await ListRemoteFolderAsync(channel, items[0].Path, longFormat, all, columns, stop).ConfigureAwait(false);
                    continue;
                }

                PrintRemoteItems(items, longFormat, columns);
            }
            else
            {
                // `..`, `C:\`, `~` and shares are never in a parent's listing, so a plain word that is a folder, a
                // junction too, has its own content listed.
                if (!FileWords.HasWildcard(word) && await HereFolderOfAsync(word.Text).WaitAsync(stop).ConfigureAwait(false) is { } folder)
                {
                    await ListHereFolderAsync(folder, longFormat, all, columns, stop).ConfigureAwait(false);
                    continue;
                }

                var items = await ExpandLocalAsync(word, stop).ConfigureAwait(false);
                if (items.Count == 0)
                {
                    Say(word.Text, "nothing matches");
                    continue;
                }

                if (items.Count == 1 && items[0].Kind == FileKind.Folder && !FileWords.HasWildcard(word))
                {
                    await ListHereFolderAsync(await HereAsync(word.Text).ConfigureAwait(false), longFormat, all, columns, stop).ConfigureAwait(false);
                }
                else
                {
                    PrintLocalItems(items, longFormat, all, columns);
                }
            }
        }
    }

    private async Task ListFolderAsync(bool server, string folder, bool longFormat, bool all, int columns, CancellationToken stop)
    {
        if (server)
        {
            SftpClient channel = Channel();
            await ListRemoteFolderAsync(channel, folder, longFormat, all, columns, stop).ConfigureAwait(false);
        }
        else
        {
            await ListHereFolderAsync(folder, longFormat, all, columns, stop).ConfigureAwait(false);
        }
    }

    private async Task ListRemoteFolderAsync(SftpClient channel, string folder, bool longFormat, bool all, int columns, CancellationToken stop)
    {
        var items = new List<RemoteItem>();
        await foreach (ISftpFile file in RemoteFiles.NamesAsync(channel, folder, stop).ConfigureAwait(false))
        {
            if (!all && file.Name.StartsWith('.'))
            {
                continue;
            }

            items.Add(ItemOf(JoinRemote(folder, file.Name), file.Name, file.Attributes));
        }

        PrintRemoteItems(items, longFormat, columns);
    }

    /// <summary>
    /// Reads a local folder once for the running command, so that its words share one listing. A reading that fails is
    /// not kept, so the next word asks again.
    /// </summary>
    private async Task<IReadOnlyList<FileEntry>> ListHereAsync(string folder, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (_hereListings?.TryGetValue(folder, out IReadOnlyList<FileEntry>? listed) == true)
        {
            return listed;
        }

        IReadOnlyList<FileEntry> entries = await desk.Here.ListAsync(folder, stop).ConfigureAwait(false);
        if (_hereListings is { } listings)
        {
            listings[folder] = entries;
        }

        return entries;
    }

    private async Task ListHereFolderAsync(string folder, bool longFormat, bool all, int columns, CancellationToken stop)
    {
        IReadOnlyList<FileEntry> entries = await ListHereAsync(folder, stop).ConfigureAwait(false);
        PrintLocalItems([.. entries.Select(entry => new LocalItem(Path.Combine(folder, entry.Name), entry.Name, entry.Kind, entry))], longFormat, all, columns);
    }

    private void PrintRemoteItems(List<RemoteItem> items, bool longFormat, int columns)
    {
        List<RemoteItem> shown = [.. items
            .OrderBy(item => item.IsFolder ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)];
        if (longFormat)
        {
            PrintLong([.. shown.Select(item => (
                item.Details,
                item.IsFolder ? string.Empty : FileText.Size(item.Size),
                item.Changed,
                FileWords.Visible(item.Name) + (item.IsFolder ? "/" : string.Empty)))]);
        }
        else
        {
            PrintColumns([.. shown.Select(item => FileWords.Visible(item.Name) + (item.IsFolder ? "/" : string.Empty))], columns);
        }
    }

    private void PrintLocalItems(List<LocalItem> items, bool longFormat, bool all, int columns)
    {
        List<LocalItem> shown = [.. items
            .Where(item => all || !item.Entry.Hidden)
            .OrderBy(item => item.Kind == FileKind.Folder ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)];
        if (longFormat)
        {
            PrintLong([.. shown.Select(item => (
                item.Entry.Details,
                FileText.Size(item.Entry.Size),
                item.Entry.Changed,
                FileWords.Visible(item.Name) + (item.Kind == FileKind.Folder ? "\\" : string.Empty)))]);
        }
        else
        {
            PrintColumns([.. shown.Select(item => FileWords.Visible(item.Name) + (item.Kind == FileKind.Folder ? "\\" : string.Empty))], columns);
        }
    }

    private void PrintLong(List<(string Details, string Size, DateTime Changed, string Name)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        int detailsWidth = rows.Max(row => row.Details.Length);
        int sizeWidth = rows.Max(row => row.Size.Length);
        int changedWidth = rows.Max(row => Changed(row.Changed).Length);
        var lines = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            string details = detailsWidth == 0 ? string.Empty : row.Details.PadRight(detailsWidth) + " ";
            lines.Add($"{details}{row.Size.PadLeft(sizeWidth)} {Changed(row.Changed).PadRight(changedWidth)} {row.Name}".TrimEnd());
        }

        desk.Print(string.Join('\n', lines));
    }

    private void PrintColumns(List<string> names, int columns)
    {
        if (names.Count > 0)
        {
            desk.Print(InColumns(names, columns));
        }
    }

    /// <summary>Puts as many names on a row as fit. A wide character takes two cells.</summary>
    internal static string InColumns(IReadOnlyList<string> names, int columns)
    {
        int width = names.Max(ViewerText.Cells) + 2;
        int perRow = Math.Max(1, Math.Max(columns, 1) / width);
        var lines = new List<string>();
        for (int i = 0; i < names.Count; i += perRow)
        {
            lines.Add(string.Concat(names.Skip(i).Take(perRow).Select(name => name + new string(' ', width - ViewerText.Cells(name)))).TrimEnd());
        }

        return string.Join('\n', lines);
    }

    private async Task ChangeFolderAsync(bool server, FileWord[] args, CancellationToken stop)
    {
        string typed = args.Length == 0 ? string.Empty : args[0].Text;
        string folder = server
            ? LiteralPath(typed)
            : await HereAsync(typed).ConfigureAwait(false);
        string? refusal = server
            ? await desk.GoServerAsync(folder, stop).WaitAsync(stop).ConfigureAwait(false)
            : await desk.GoHereAsync(folder, stop).WaitAsync(stop).ConfigureAwait(false);
        if (refusal is not null)
        {
            Say(typed.Length == 0 ? "~" : typed, refusal);
        }
    }

    private async Task GetAsync(FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags("get", args, out string flags, out FileWord[] words))
        {
            return;
        }

        bool recursive = flags.Contains('r');
        if (words.Length == 0)
        {
            desk.Print("get: a name is needed");
            return;
        }

        if (HereFolder.Length == 0)
        {
            desk.Print("the drives cannot take a copy");
            return;
        }

        FileWord source = words[0];
        string? target = words.Length > 1 ? words[1].Text : null;
        SftpClient channel = Channel();
        var items = await ExpandRemoteAsync(source, channel, stop).ConfigureAwait(false);
        if (items.Count == 0)
        {
            Say(source.Text, "nothing matches");
            return;
        }

        (string toFolder, string? toName, string? refusal) = await HereTargetAsync(target).ConfigureAwait(false);
        if (refusal is not null)
        {
            desk.Print(refusal);
            return;
        }

        if (items.Count > 1 && toName is not null)
        {
            Say(target, "not a folder");
            return;
        }

        var copies = new List<CopyItem>();
        foreach (RemoteItem item in items)
        {
            if (item.IsFolder && !recursive)
            {
                Say(item.Name, "a folder, use -r");
                continue;
            }

            copies.Add(new CopyItem(CopyDirection.ToHere, ParentRemote(item.Path), EntryFor(item), toFolder, items.Count == 1 ? toName : null, Overwrite: true));
        }

        if (copies.Count > 0)
        {
            StartCopy($"get {source.Text}", server: false, copies);
        }
    }

    private async Task PutAsync(FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags("put", args, out string flags, out FileWord[] words))
        {
            return;
        }

        bool recursive = flags.Contains('r');
        if (words.Length == 0)
        {
            desk.Print("put: a name is needed");
            return;
        }

        FileWord source = words[0];
        string? target = words.Length > 1 ? words[1].Text : null;
        if (IsInNoFolder(source))
        {
            desk.Print("put: a full path is needed");
            return;
        }

        var items = await ExpandLocalAsync(source, stop).ConfigureAwait(false);
        if (items.Count == 0)
        {
            Say(source.Text, "nothing matches");
            return;
        }

        SftpClient channel = Channel();
        (string toFolder, string? toName, string? refusal) = await ServerTargetAsync(target, channel, stop).ConfigureAwait(false);
        if (refusal is not null)
        {
            desk.Print(refusal);
            return;
        }

        if (items.Count > 1 && toName is not null)
        {
            Say(target, "not a folder");
            return;
        }

        var copies = new List<CopyItem>();
        foreach (LocalItem item in items)
        {
            if (item.Kind == FileKind.Folder && !recursive)
            {
                Say(item.Name, "a folder, use -r");
                continue;
            }

            copies.Add(new CopyItem(CopyDirection.ToServer, Path.GetDirectoryName(item.Path) ?? HereFolder, item.Entry, toFolder, items.Count == 1 ? toName : null, Overwrite: true));
        }

        if (copies.Count > 0)
        {
            StartCopy($"put {source.Text}", server: true, copies);
        }
    }

    /// <summary>True for a name without a folder while the pane shows the drives.</summary>
    private bool IsInNoFolder(FileWord word) => HereFolder.Length == 0 && !Path.IsPathRooted(desk.Here.Filled(word.Text, HereFolder));

    private async Task MultiCopyAsync(bool server, FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags(server ? "mget" : "mput", args, out string flags, out FileWord[] words))
        {
            return;
        }

        bool recursive = flags.Contains('r');
        if (words.Length == 0)
        {
            Say(server ? "mget" : "mput", "a name is needed");
            return;
        }

        if (server && HereFolder.Length == 0)
        {
            desk.Print("the drives cannot take a copy");
            return;
        }

        if (!server && words.Any(IsInNoFolder))
        {
            desk.Print("mput: a full path is needed");
            return;
        }

        var items = new List<CopyItem>();
        var named = new HashSet<string>(server ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase); // *.log a* can name one file twice
        SftpClient? channel = server ? Channel() : null;
        foreach (FileWord word in words)
        {
            stop.ThrowIfCancellationRequested();
            bool matched = false;
            if (server)
            {
                foreach (RemoteItem item in await ExpandRemoteAsync(word, channel!, stop).ConfigureAwait(false))
                {
                    matched = true;
                    if (item.IsFolder && !recursive)
                    {
                        Say(item.Name, "a folder, use -r");
                        continue;
                    }

                    if (named.Add(item.Path))
                    {
                        items.Add(new CopyItem(CopyDirection.ToHere, ParentRemote(item.Path), EntryFor(item), HereFolder, null, Overwrite: true));
                    }
                }
            }
            else
            {
                foreach (LocalItem item in await ExpandLocalAsync(word, stop).ConfigureAwait(false))
                {
                    matched = true;
                    if (item.Kind == FileKind.Folder && !recursive)
                    {
                        Say(item.Name, "a folder, use -r");
                        continue;
                    }

                    if (named.Add(item.Path))
                    {
                        items.Add(new CopyItem(CopyDirection.ToServer, Path.GetDirectoryName(item.Path) ?? HereFolder, item.Entry, ServerFolder, null, Overwrite: true));
                    }
                }
            }

            if (!matched)
            {
                Say(word.Text, "nothing matches");
            }
        }

        if (items.Count > 0)
        {
            string label = $"{(server ? "mget" : "mput")} {string.Join(' ', words.Select(word => word.Text))}";
            StartCopy(label, !server, items);
        }
    }

    private void StartCopy(string label, bool server, IReadOnlyList<CopyItem> items)
    {
        Task<CopyReport> copy = desk.CopyAsync(items);
        _ = AnnounceAsync(label, copy, server);
    }

    private async Task AnnounceAsync(string label, Task<CopyReport> copy, bool server)
    {
        try
        {
            CopyReport report = await copy.ConfigureAwait(false);
            Say(label, report.Summary);
            foreach (CopyProblem problem in report.Skipped.Concat(report.Failed).Concat(report.Grew).Take(20))
            {
                Say(problem.Name, problem.Reason);
            }
        }
        catch (Exception ex)
        {
            // Nobody awaits this task and the tab may be closing, so the error is printed if there is still a line for
            // it.
            Say(label, OneLine(ex.Message));
        }

        await ReadAgainAsync(server).ConfigureAwait(false);
    }

    private async Task RemoveAsync(FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags("rm", args, out string flags, out FileWord[] words))
        {
            return;
        }

        if (words.Length == 0)
        {
            desk.Print("rm: a name is needed");
            return;
        }

        bool recursive = flags.Contains('r');
        SftpClient channel = Channel();
        string? paneRealPath = null;
        foreach (FileWord word in words)
        {
            if (stop.IsCancellationRequested)
            {
                StopOnce();
                return;
            }

            List<RemoteItem>? items = await FindAsync(word, channel, stop).ConfigureAwait(false);
            if (items is null)
            {
                continue;
            }

            foreach (RemoteItem item in items)
            {
                if (stop.IsCancellationRequested)
                {
                    StopOnce();
                    return;
                }

                // The pane's folder is resolved once per command, and only for folders, because a plain file can never
                // contain it.
                bool inside = IsInOrAbove(item.Path, ServerFolder);
                if (!inside && item.IsFolder && !item.IsLink)
                {
                    try
                    {
                        paneRealPath ??= await channel.ResolvePathAsync(ServerFolder, stop).ConfigureAwait(false);
                        string real = await channel.ResolvePathAsync(item.Path, stop).ConfigureAwait(false);
                        inside = IsInOrAbove(real, paneRealPath);
                    }
                    catch (SftpPathNotFoundException)
                    {
                        inside = false;
                    }
                }
                if (inside)
                {
                    Say(item.Name, "you are in it");
                    continue;
                }

                if (item.IsLink || !item.IsFolder)
                {
                    await RemoteDelete.RunAsync(
                        channel,
                        item.Path,
                        item.Name,
                        false,
                        IsGone,
                        (name, ex) => Say(name, OneLine(RemoteFiles.WhyNot(name, ex))),
                        stop).ConfigureAwait(false);
                    if (stop.IsCancellationRequested)
                    {
                        StopOnce();
                        return;
                    }

                    continue;
                }

                if (!recursive)
                {
                    Say(item.Name, "a folder, use -r");
                    continue;
                }

                await RemoteDelete.RunAsync(
                    channel,
                    item.Path,
                    item.Name,
                    true,
                    IsGone,
                    (name, ex) => Say(name, OneLine(RemoteFiles.WhyNot(name, ex))),
                    stop).ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                {
                    StopOnce();
                    return;
                }
            }
        }
    }

    private async Task RemoveFolderAsync(FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags("rmdir", args, out _, out FileWord[] words))
        {
            return;
        }

        if (words.Length == 0)
        {
            desk.Print("rmdir: a name is needed");
            return;
        }

        SftpClient channel = Channel();
        foreach (FileWord word in words)
        {
            List<RemoteItem>? items = await FindAsync(word, channel, stop).ConfigureAwait(false);
            if (items is null)
            {
                continue;
            }

            foreach (RemoteItem item in items)
            {
                if (!item.IsFolder)
                {
                    Say(item.Name, "not a folder");
                    continue;
                }

                try
                {
                    if (await IsInOrAboveServerFolderAsync(item.Path).ConfigureAwait(false))
                    {
                        Say(item.Name, "you are in it");
                        continue;
                    }

                    await channel.DeleteDirectoryAsync(item.Path, stop).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsGone(ex))
                {
                    Say(item.Name, OneLine(ex.Message));
                }
            }
        }
    }

    private async Task MakeFolderAsync(bool server, FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags(server ? "mkdir" : "lmkdir", args, out _, out FileWord[] words))
        {
            return;
        }

        if (words.Length == 0)
        {
            Say(server ? "mkdir" : "lmkdir", "a name is needed");
            return;
        }

        SftpClient? channel = server ? Channel() : null;
        foreach (FileWord word in words)
        {
            try
            {
                if (server)
                {
                    string folder = LiteralPath(word.Text);
                    if (await RemoteAttributesAsync(channel!, folder, stop).ConfigureAwait(false) is not null)
                    {
                        Say(word.Text, "already there");
                        continue;
                    }

                    await channel!.CreateDirectoryAsync(folder, stop).ConfigureAwait(false);
                }
                else
                {
                    if (HereFolder.Length == 0)
                    {
                        desk.Print("the drives cannot take a copy");
                        continue;
                    }

                    string folder = await desk.Here.ResolveAsync(word.Text, HereFolder).ConfigureAwait(false);
                    if (Directory.Exists(folder) || File.Exists(folder))
                    {
                        Say(word.Text, "already there");
                        continue;
                    }

                    Directory.CreateDirectory(folder);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (!server || !IsGone(ex)))
            {
                Say(word.Text, OneLine(ex.Message));
            }
        }
    }

    private async Task RenameAsync(FileWord[] args, CancellationToken stop)
    {
        if (args.Length < 2)
        {
            desk.Print("rename: two names are needed");
            return;
        }

        string oldPath = LiteralPath(args[0].Text);
        string newPath = LiteralPath(args[1].Text);
        SftpClient channel = Channel();
        if (await RemoteAttributesAsync(channel, oldPath, stop).ConfigureAwait(false) is null)
        {
            Say(args[0].Text, "nothing matches");
            return;
        }

        if (await RemoteAttributesAsync(channel, newPath, stop).ConfigureAwait(false) is not null)
        {
            Say(args[1].Text, "already there");
            return;
        }

        await channel.RenameFileAsync(oldPath, newPath, stop).ConfigureAwait(false);
    }

    private async Task ChangeModeAsync(FileWord[] args, CancellationToken stop)
    {
        if (args.Length < 2 || !IsOctal(args[0].Text))
        {
            desk.Print("chmod: a mode (3 or 4 octal digits) and a name are needed");
            return;
        }

        short mode = short.Parse(args[0].Text, NumberStyles.None, CultureInfo.InvariantCulture);
        SftpClient channel = Channel();
        foreach (FileWord word in args.Skip(1))
        {
            List<RemoteItem>? items = await FindAsync(word, channel, stop).ConfigureAwait(false);
            if (items is null)
            {
                continue;
            }

            foreach (RemoteItem item in items)
            {
                stop.ThrowIfCancellationRequested(); // Ctrl+C stops at once
                try
                {
                    (string target, SftpFileAttributes attributes) = await ToSetAsync(item, channel, stop).ConfigureAwait(false);

                    // As in a Linux shell, three digits keep a folder's set-user and set-group bits.
                    int kept = args[0].Text.Length == 3 && attributes.IsDirectory
                        ? (attributes.IsUIDBitSet ? 4000 : 0) + (attributes.IsGroupIDBitSet ? 2000 : 0)
                        : 0;
                    attributes.SetPermissions((short)(mode + kept));
                    channel.SetAttributes(target, attributes);
                    }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsGone(ex))
                {
                    Say(item.Name, OneLine(ex.Message));
                }
            }
        }
    }

    private async Task ChangeOwnerAsync(bool group, FileWord[] args, CancellationToken stop)
    {
        if (args.Length < 2 || !int.TryParse(args[0].Text, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            Say(group ? "chgrp" : "chown", "a number and a name are needed");
            return;
        }

        SftpClient channel = Channel();
        foreach (FileWord word in args.Skip(1))
        {
            List<RemoteItem>? items = await FindAsync(word, channel, stop).ConfigureAwait(false);
            if (items is null)
            {
                continue;
            }

            foreach (RemoteItem item in items)
            {
                try
                {
                    (string target, SftpFileAttributes attributes) = await ToSetAsync(item, channel, stop).ConfigureAwait(false);
                    if (group)
                    {
                        attributes.GroupId = number;
                    }
                    else
                    {
                        attributes.UserId = number;
                    }

                    channel.SetAttributes(target, attributes);
                    }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsGone(ex))
                {
                    Say(item.Name, OneLine(ex.Message));
                }
            }
        }
    }

    /// <summary>
    /// Returns the path to set (a link's target) and its current attributes. SFTP sets by name and follows links, so a
    /// name that has since become a link is refused.
    /// </summary>
    private static async Task<(string Path, SftpFileAttributes Attributes)> ToSetAsync(RemoteItem item, SftpClient channel, CancellationToken stop)
    {
        string path = item.IsLink ? await channel.ResolvePathAsync(item.Path, stop).ConfigureAwait(false) : item.Path;
        SftpFileAttributes attributes = await channel.GetAttributesAsync(path, stop).ConfigureAwait(false);
        // A server that follows no link returns the link's own path, so that one was a link from the start.
        return attributes.IsSymbolicLink && !(item.IsLink && path == item.Path) ? throw new IOException(CopyQueue.NoFileNow(link: true)) : (path, attributes);
    }

    private async Task LinkAsync(string line, FileWord[] args, CancellationToken stop)
    {
        if (!TryFlags("ln", args, out string flags, out FileWord[] words) || !flags.Contains('s') || words.Length < 2)
        {
            desk.Print("ln: -s <target> <name> is needed");
            return;
        }

        // A link keeps the text as typed, relative to its own folder. Only a shell knows ~, so it is written out here.
        FileWord pointed = words[0];
        string target = pointed.Text;
        if (pointed.Bare == "~" || pointed.Bare.StartsWith("~/", StringComparison.Ordinal))
        {
            target = HomePath(target);
        }
        else if (target.StartsWith("./~", StringComparison.Ordinal) && line[pointed.Start] is '"' or '\'' && line[pointed.Start + 1] == '~')
        {
            target = target[2..]; // the ./ was added by Split, for names on the server
        }

        string linkPath = LiteralPath(words[1].Text);
        SftpClient channel = Channel();
        if (await RemoteAttributesAsync(channel, linkPath, stop).ConfigureAwait(false) is not null)
        {
            Say(words[1].Text, "already there");
            return;
        }

        channel.SymbolicLink(target, linkPath);
    }

    private static void PrintHelp(IFileDesk desk)
    {
        foreach (Command command in Commands)
        {
            if (command.Help is { } line)
            {
                desk.Print(line);
            }
        }
    }

    /// <summary>For a command that is done at once.</summary>
    private Task Do(Action<IFileDesk> what)
    {
        what(desk);
        return Task.CompletedTask;
    }

    private Task Print(string text) => Do(desk => desk.Print(text));

    /// <summary>Returns null if nothing matches or the server refuses, after saying so.</summary>
    private async Task<List<RemoteItem>?> FindAsync(FileWord word, SftpClient channel, CancellationToken stop)
    {
        try
        {
            List<RemoteItem> items = await ExpandRemoteAsync(word, channel, stop).ConfigureAwait(false);
            if (items.Count > 0)
            {
                return items;
            }

            Say(word.Text, "nothing matches");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsGone(ex))
        {
            Say(word.Text, OneLine(ex.Message));
        }

        return null;
    }

    private async Task<List<RemoteItem>> ExpandRemoteAsync(FileWord word, SftpClient channel, CancellationToken stop)
    {
        var items = new List<RemoteItem>();
        bool wildcard = FileWords.HasWildcard(word);
        string typed = word.Text.TrimEnd('/');
        if (typed.Length == 0)
        {
            typed = "/";
        }

        if (!wildcard)
        {
            string resolved = LiteralPath(typed);
            if (resolved == "/")
            {
                items.Add(new RemoteItem("/", "/", IsFolder: true, IsLink: false));
                return items;
            }

            if (await RemoteAttributesAsync(channel, resolved, stop).ConfigureAwait(false) is { } found)
            {
                items.Add(ItemOf(resolved, NameRemote(resolved), found));
            }

            return items;
        }

        (string folder, string pattern) = SplitPattern(typed, server: true);
        string wildcardFolder = LiteralPath(folder.Length == 0 ? "." : folder);

        try
        {
            await foreach (ISftpFile file in RemoteFiles.NamesAsync(channel, wildcardFolder, stop).ConfigureAwait(false))
            {
                if (FileWords.Matches(pattern, file.Name, ignoreCase: false))
                {
                    items.Add(ItemOf(JoinRemote(wildcardFolder, file.Name), file.Name, file.Attributes));
                }
            }
        }
        catch (SftpPathNotFoundException)
        {
            // Nothing there.
        }

        return items;
    }

    private async Task<List<LocalItem>> ExpandLocalAsync(FileWord word, CancellationToken stop)
    {
        bool wildcard = FileWords.HasWildcard(word);

        // A pattern is taken as typed. The folder before it is filled in when it is resolved.
        string typed = (wildcard ? word.Text : desk.Here.Filled(word.Text, HereFolder)).TrimEnd('\\', '/');
        (string folder, string pattern) = SplitPattern(typed, server: false);
        var items = new List<LocalItem>();
        string parent;
        try
        {
            parent = await desk.Here.ResolveAsync(folder.Length == 0 ? "." : folder, HereFolder).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return items;
        }

        IReadOnlyList<FileEntry> entries;
        try
        {
            entries = await ListHereAsync(parent, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return items;
        }

        foreach (FileEntry entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            if (wildcard
                ? FileWords.Matches(pattern, entry.Name, ignoreCase: true)
                : string.Equals(entry.Name, pattern, StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new LocalItem(Path.Combine(parent, entry.Name), entry.Name, entry.Kind, entry));
            }
        }

        return items;
    }

    private async Task<(string Folder, string? Name, string? Refusal)> HereTargetAsync(string? target)
    {
        if (target is null)
        {
            return (HereFolder, null, null);
        }

        string filled = desk.Here.Filled(target, HereFolder);
        bool slash = filled.EndsWith('/') || filled.EndsWith('\\');
        string resolved = await HereAsync(target).ConfigureAwait(false);
        if (Directory.Exists(resolved))
        {
            return (resolved, null, null);
        }

        // A drive or a share that is not there is in no folder either.
        return slash || Path.GetDirectoryName(resolved) is not { } folder
            ? (HereFolder, null, $"{target}: no such folder")
            : (folder, Path.GetFileName(resolved), null);
    }

    private async Task<(string Folder, string? Name, string? Refusal)> ServerTargetAsync(string? target, SftpClient channel, CancellationToken stop)
    {
        if (target is null)
        {
            return (ServerFolder, null, null);
        }

        bool slash = target.EndsWith('/');
        string resolved = LiteralPath(target);
        if (await IsServerFolderAsync(channel, resolved, stop).ConfigureAwait(false))
        {
            return (resolved, null, null);
        }

        return slash
            ? (ServerFolder, null, $"{target}: no such folder")
            : (ParentRemote(resolved), NameRemote(resolved), null);
    }

    /// <summary>Stopped only between two answers: nobody would close a folder that the server is still opening.</summary>
    private static async Task<IReadOnlyList<string>> RemoteNamesAsync(SftpClient channel, string folder, CancellationToken stop)
    {
        var names = new List<string>();
        await foreach (ISftpFile file in RemoteFiles.NamesAsync(channel, folder, CancellationToken.None).ConfigureAwait(false))
        {
            stop.ThrowIfCancellationRequested();
            names.Add(file.Name);
        }

        return names;
    }

    /// <summary>A link to a folder counts too.</summary>
    private static async Task<bool> IsServerFolderAsync(SftpClient channel, string path, CancellationToken stop)
    {
        SftpFileAttributes? found = await RemoteAttributesAsync(channel, path, stop).ConfigureAwait(false);
        if (found is { IsSymbolicLink: true })
        {
            try
            {
                string target = await channel.ResolvePathAsync(path, stop).ConfigureAwait(false);
                found = await RemoteAttributesAsync(channel, target, stop).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException)
            {
                return false;
            }
        }

        return found is { IsDirectory: true };
    }

    private static async Task<SftpFileAttributes?> RemoteAttributesAsync(SftpClient channel, string path, CancellationToken stop)
    {
        try
        {
            return await channel.GetAttributesAsync(path, stop).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>An option such as <c>-r</c> is not a name, so it does not shift the position of the names.</summary>
    private static bool IsOptionOf(Command? command, FileWord word) => command?.Options is not null && IsOption(word);

    private static bool IsOption(FileWord word) => !word.Quoted && word.Text.Length > 1 && word.Text[0] == '-';

    private bool TryFlags(string command, FileWord[] args, out string flags, out FileWord[] words)
    {
        string allowed = s_byName[command].Options ?? string.Empty;
        var letters = new System.Text.StringBuilder();
        var rest = new List<FileWord>();
        foreach (FileWord word in args)
        {
            if (IsOption(word))
            {
                foreach (char letter in word.Text[1..])
                {
                    if (!allowed.Contains(letter, StringComparison.Ordinal))
                    {
                        Say(command, $"-{letter} is not an option");
                        flags = string.Empty;
                        words = [];
                        return false;
                    }

                    _ = letters.Append(letter);
                }
            }
            else
            {
                rest.Add(word);
            }
        }

        flags = letters.ToString();
        words = [.. rest];
        return true;
    }

    private static (string Folder, string Pattern) SplitPattern(string typed, bool server)
    {
        int slash = server ? typed.LastIndexOf('/') : typed.LastIndexOfAny('/', '\\');
        if (slash < 0)
        {
            return (string.Empty, typed);
        }

        if (slash == 0)
        {
            return (typed[..1], typed[1..]);
        }

        string folder = typed[..slash];
        if (!server && folder.Length == 2 && char.IsAsciiLetter(folder[0]) && folder[1] == ':')
        {
            folder += typed[slash];
        }

        return (folder, typed[(slash + 1)..]);
    }

    private static string PathFolder(string typed, bool server)
    {
        int slash = server ? typed.LastIndexOf('/') : typed.LastIndexOfAny('/', '\\');
        if (slash < 0)
        {
            return ".";
        }

        if (slash == 0)
        {
            return typed[..1];
        }

        string folder = typed[..slash];
        return !server && folder.Length == 2 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' ? folder + typed[slash] : folder;
    }

    private static string PathName(string typed, bool server)
    {
        int slash = server ? typed.LastIndexOf('/') : typed.LastIndexOfAny('/', '\\');
        return slash < 0 ? typed : typed[(slash + 1)..];
    }

    /// <summary>Throws with the typed name in the message if it cannot be a path on this PC.</summary>
    private async Task<string> HereAsync(string typed)
    {
        try
        {
            return await desk.Here.ResolveAsync(typed, HereFolder).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new IOException($"{FileWords.Visible(typed)}: {ex.Message}", ex);
        }
    }

    /// <summary>Returns null if the word is not a folder on this PC.</summary>
    private async Task<string?> HereFolderOfAsync(string typed)
    {
        try
        {
            string resolved = await desk.Here.ResolveAsync(typed, HereFolder).ConfigureAwait(false);
            return Directory.Exists(resolved) ? resolved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string JoinRemote(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;

    /// <summary>
    /// Makes the path absolute without asking the server. Resolving would follow a link, and rename and ln must act on
    /// the link itself.
    /// </summary>
    private string LiteralPath(string typed)
    {
        string path = typed;
        if (path.Length == 0)
        {
            path = desk.Server.Home;
        }
        else if (path == "~")
        {
            path = desk.Server.Home;
        }
        else if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            path = HomePath(path);
        }
        else if (!path.StartsWith('/'))
        {
            path = JoinRemote(ServerFolder, path);
        }

        return Normalize(path);
    }

    /// <summary>Replaces a leading <c>~</c> with the server's home folder and leaves the rest as it is.</summary>
    private string HomePath(string typed)
    {
        string home = desk.Server.Home;
        return typed == "~" ? home : (home == "/" ? string.Empty : home) + typed[1..];
    }

    private static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (string part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(part);
        }

        return "/" + string.Join('/', parts);
    }

    private static string ParentRemote(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    private static string NameRemote(string path)
    {
        int slash = path.LastIndexOf('/');
        return path[(slash + 1)..];
    }

    private static RemoteItem ItemOf(string path, string name, SftpFileAttributes attributes) =>
        new(path, name, attributes.IsDirectory, attributes.IsSymbolicLink, Details(attributes),
            attributes.IsDirectory ? 0 : (long)attributes.Size, attributes.LastWriteTimeUtc)
        {
            // A server that does not say what kind it is gets it taken as a file.
            IsOther = attributes.IsNamedPipe || attributes.IsSocket || attributes.IsCharacterDevice || attributes.IsBlockDevice,
        };

    /// <summary>
    /// Uses the listing, as another lstat costs a round trip per file. Pipes and devices are marked so the copy skips
    /// them; they may never end or answer.
    /// </summary>
    private static FileEntry EntryFor(RemoteItem item) =>
        new(item.Name, item.IsLink ? FileKind.Link : item.IsFolder ? FileKind.Folder : item.IsOther ? FileKind.Other : FileKind.File,
            item.IsFolder ? 0 : item.Size, item.Changed, item.Name.StartsWith('.'))
        {
            Details = item.Details,
        };

    private static string Details(SftpFileAttributes attributes) =>
        $"{Permissions(attributes)} {attributes.UserId.ToString(CultureInfo.InvariantCulture)} {attributes.GroupId.ToString(CultureInfo.InvariantCulture)}";

    private static string Permissions(SftpFileAttributes attributes) =>
        $"{(attributes.OwnerCanRead ? 'r' : '-')}{(attributes.OwnerCanWrite ? 'w' : '-')}{(attributes.OwnerCanExecute ? 'x' : '-')}" +
        $"{(attributes.GroupCanRead ? 'r' : '-')}{(attributes.GroupCanWrite ? 'w' : '-')}{(attributes.GroupCanExecute ? 'x' : '-')}" +
        $"{(attributes.OthersCanRead ? 'r' : '-')}{(attributes.OthersCanWrite ? 'w' : '-')}{(attributes.OthersCanExecute ? 'x' : '-')}";

    /// <summary>The time of this year's files, and the date with its year of others.</summary>
    private static string Changed(DateTime utc)
    {
        if (utc == DateTime.MinValue)
        {
            return string.Empty;
        }

        DateTime changed = utc.ToLocalTime();
        return changed.ToString(changed.Year == DateTime.Now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool IsOctal(string text) =>
        text.Length is 3 or 4 && text.All(character => character is >= '0' and <= '7');

    private static string CompleteOne(string name, bool folder, bool server)
    {
        string? quoted = FileWords.Quote(name);
        if (quoted is null)
        {
            return name;
        }

        bool wasQuoted = quoted.Length >= 2 && (quoted[0] == '"' || quoted[0] == '\'') && quoted[^1] == quoted[0];
        if (folder)
        {
            string suffix = server ? "/" : "\\";
            return wasQuoted ? quoted[..^1] + suffix : quoted + suffix;
        }

        return quoted + " ";
    }

    private static string Common(List<string> names, bool ignoreCase)
    {
        string common = names[0];
        foreach (string name in names.Skip(1))
        {
            int length = 0;
            while (length < common.Length && length < name.Length &&
                (ignoreCase
                    ? char.ToUpperInvariant(common[length]) == char.ToUpperInvariant(name[length])
                    : common[length] == name[length]))
            {
                length++;
            }

            common = common[..length];
        }

        return common;
    }

    private async Task<bool> IsInOrAboveServerFolderAsync(string path)
    {
        if (IsInOrAbove(path, ServerFolder))
        {
            return true;
        }

        try
        {
            string item = await Channel().ResolvePathAsync(path, CancellationToken.None).ConfigureAwait(false);
            string folder = await Channel().ResolvePathAsync(ServerFolder, CancellationToken.None).ConfigureAwait(false);
            return IsInOrAbove(item, folder);
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
    }

    private static bool IsInOrAbove(string path, string folder)
    {
        string folderText = folder.TrimEnd('/');
        string item = path.TrimEnd('/');
        if (item.Length == 0)
        {
            item = "/";
        }

        if (item == "/" || item == folderText)
        {
            return true;
        }

        return (folderText + "/").StartsWith(item + "/", StringComparison.Ordinal);
    }

    /// <summary>Nothing more can be asked on the command channel: it, or the connection, is gone.</summary>
    private bool IsGone(Exception ex) =>
        ex is SshConnectionException or ObjectDisposedException || Session.EndsChannel(ex) || !desk.Server.HasConnection;

    private void Say(string? name, string reason) => desk.Print($"{FileWords.Visible(name ?? string.Empty)}: {reason}");

    private static string OneLine(string message)
    {
        string line = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length == 0 ? "the command failed" : line;
    }

    private sealed record RemoteItem(string Path, string Name, bool IsFolder, bool IsLink,
        string Details = "", long Size = 0, DateTime Changed = default)
    {
        /// <summary>It is a pipe, a socket or a device.</summary>
        public bool IsOther { get; init; }
    }

    private sealed record LocalItem(string Path, string Name, FileKind Kind, FileEntry Entry);
}
