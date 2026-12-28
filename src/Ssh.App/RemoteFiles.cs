using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

/// <summary>The server's files, over the tab's own connection (PLAN.md 7.1).</summary>
public sealed class RemoteFiles : IFileSide, IAsyncDisposable
{
    private readonly Session _session;
    private readonly SharedClient _shared;
    private readonly SshClient _client;
    private readonly SftpClient _browsing;
    private bool _disposed;
    private volatile bool _channelEnded;

    internal RemoteFiles(Session session, SharedClient shared, SshClient client, SftpClient browsing, string command = "")
    {
        Command = command;
        _session = session;
        _shared = shared;
        _client = client;
        _browsing = browsing;
        _browsing.LiteralPaths = true;
    }

    /// <summary>
    /// Empty for the server's own SFTP (PLAN.md 7.1). Every channel uses it, so waiting or cut work keeps the same
    /// rights or stops.
    /// </summary>
    internal string Command { get; }

    /// <summary>The account the command names, such as <c>root</c>; else null.</summary>
    internal string? CommandUser => FilesCommand.UserOf(Command);

    /// <summary>False also after an unreadable answer, which breaks the channel; the file tab then opens another.</summary>
    public bool IsConnected => !_disposed && !_channelEnded && _browsing.IsConnected;

    /// <summary>Copies, searches and commands have their own channels and go on while this is true.</summary>
    internal bool HasConnection => Session.IsLive(_client);

    /// <summary>Whether both use the same connection, and it is up.</summary>
    internal bool SharesConnection(RemoteFiles other) => ReferenceEquals(_client, other._client) && HasConnection;

    /// <summary>Why <see cref="IsConnected"/> is false while the tab's terminal is connected.</summary>
    internal string WhyEnded => !HasConnection ? "the connection is gone"
        : _browsing.IsConnected ? Session.FilesUnreadable
        : Session.FilesClosed;

    /// <summary>
    /// Asks off the caller's (UI) thread: SSH.NET sends before it first awaits, and a stalled server holds the sender.
    /// Send errors become <see cref="IOException"/>, which callers report.
    /// </summary>
    private async Task<T> AskAsync<T>(Func<SftpClient, Task<T>> ask, SftpClient? own = null, CancellationToken stop = default)
    {
        Task<T> asked = Task.Run(() => AskHereAsync(ask, own), stop);
        try
        {
            return await asked.WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The request may be stuck in a send; ignore how it ends.
            _ = asked.ContinueWith(static left => _ = left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<T> AskHereAsync<T>(Func<SftpClient, Task<T>> ask, SftpClient? own)
    {
        try
        {
            return await ask(own ?? _browsing).ConfigureAwait(false);
        }
        catch (SshException ex) when (own is null && Session.EndsChannel(ex))
        {
            _channelEnded = true;
            throw;
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    /// <summary>OpenSSH's handling of open files is known, so no workarounds are needed.</summary>
    internal bool IsOpenSsh => _client.ConnectionInfo.ServerVersion?.Contains("OpenSSH", StringComparison.Ordinal) == true;

    /// <summary><c>user@host:port</c>, the connection this side lives on.</summary>
    public string Server => $"{_session.User}@{_session.Host}:{_session.Port}";

    /// <summary>
    /// Tells places apart: one address can be two machines, and a web host shows each account its own folder. The
    /// command is left out, because root's tab and the user's own write to the same places.
    /// </summary>
    internal string Account => $"{_session.User}@" + $"{_session.Host}:{_session.Port} ".ToUpperInvariant() + _session.HostKeyFingerprint;

    /// <summary>Identifies the same files at any address.</summary>
    internal string Holder => $"{_session.User} {_session.HostKeyFingerprint}";

    /// <summary>Whether a newly connected session is on the same server as these files.</summary>
    internal bool IsServerOf(Session? session) => session is not null && _session.IsOnServerOf(session);

    /// <summary>Shown in the pane's heading.</summary>
    public string Name => _session.Host;

    /// <summary><see cref="Session.OlderWarning"/> of the connection these files come over, which can outlive its terminal tab.</summary>
    internal string OlderWarning => _session.OlderWarning;

    public string Home => _browsing.WorkingDirectory;

    public string? Parent(string folder)
    {
        if (folder is "" or "/")
        {
            return null;
        }

        int slash = folder.LastIndexOf('/');
        return slash <= 0 ? "/" : folder[..slash];
    }

    public string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;

    public Task<string> ResolveAsync(string typed, string current) => RealFolderAsync(Absolute(typed, current));

    private string Absolute(string typed, string current)
    {
        string path = typed;
        if (path.Length == 0 || path == "~")
        {
            path = Home;
        }
        else if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            path = Home == "/" ? path[1..] : Home + path[1..];
        }
        else if (path[0] != '/')
        {
            string folder = current.Length == 0 ? Home : current;
            path = folder == "/" ? "/" + path : folder + "/" + path;
        }

        return path;
    }

    public async Task<(string Folder, string? Name)?> LocateAsync(string typed, string current)
    {
        string path = Absolute(typed, current).TrimEnd('/');
        string name = path[(path.LastIndexOf('/') + 1)..];
        if (name is "" or "." or "..")
        {
            return (await RealFolderAsync(path + "/").ConfigureAwait(false), null);
        }

        string folder = Parent(path)!;
        if (await FindAsync(folder, name).ConfigureAwait(false) is not { } found)
        {
            return null;
        }

        // A link to a file is shown where the link is, and so is one that leads nowhere.
        return found.Kind == FileKind.Folder || (found.Kind == FileKind.Link && await LeadsToFolderAsync(path).ConfigureAwait(false))
            ? (await RealFolderAsync(path).ConfigureAwait(false), null)
            : (await RealFolderAsync(folder).ConfigureAwait(false), name);
    }

    private async Task<bool> LeadsToFolderAsync(string link)
    {
        try
        {
            return await IsFolderAsync(await RealFolderAsync(link).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
    }

    /// <summary>More than any real folder has, so that an endless list cannot fill the memory.</summary>
    internal const int MostNames = 2_000_000;

    /// <summary>A name counts as one, plus one for each 64 letters. A million names of 64 letters are still read whole.</summary>
    internal static int CountOf(string name) => 1 + (name.Length / 64);

    internal const string TooManyNames = "too many names in one folder";

    /// <summary>A list cut off at <see cref="MostNames"/>.</summary>
    internal sealed class CutList(IEnumerable<FileEntry> entries) : List<FileEntry>(entries);

    /// <summary>For a pane: a <see cref="CutList"/> when the folder has more than <see cref="MostNames"/>.</summary>
    public Task<IReadOnlyList<FileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default) => ListAsync(folder, own: null, cancellationToken);

    /// <summary>For a copy, on its own channel. Too many names throw, because half a folder must not pass for the whole.</summary>
    internal Task<IReadOnlyList<FileEntry>> ListAsync(string folder, SftpClient? own, CancellationToken stop) => AskAsync<IReadOnlyList<FileEntry>>(async browsing =>
    {
        var entries = new List<FileEntry>();
        int names = 0;

        // Cancelling waits for the first name, or the folder would stay open on the server as long as the channel.
        bool open = false;
        using var reading = new CancellationTokenSource();
        using CancellationTokenRegistration stopped = stop.Register(() =>
        {
            if (Volatile.Read(ref open))
            {
                reading.Cancel();
            }
        });
        await foreach (ISftpFile file in browsing.ListDirectoryAsync(folder, reading.Token).ConfigureAwait(false))
        {
            Volatile.Write(ref open, true);
            stop.ThrowIfCancellationRequested();
            if (file.Name is "." or "..")
            {
                continue;
            }

            names += CountOf(file.Name);
            if (names > MostNames)
            {
                return own is null ? new CutList(entries) : throw new IOException(TooManyNames);
            }

            entries.Add(Entry(file));
        }

        return entries;
    }, own, stop);

    /// <summary>Skips <c>.</c> and <c>..</c>. Throws past <see cref="MostNames"/>, so that the memory cannot fill.</summary>
    internal static async IAsyncEnumerable<ISftpFile> NamesAsync(ISftpClient channel, string folder, [EnumeratorCancellation] CancellationToken stop)
    {
        int names = 0;
        await foreach (ISftpFile file in channel.ListDirectoryAsync(folder, stop).ConfigureAwait(false))
        {
            if (file.Name is "." or "..")
            {
                continue;
            }

            names += CountOf(file.Name);
            if (names > MostNames)
            {
                throw new IOException(TooManyNames);
            }

            yield return file;
        }
    }

    /// <summary>A link stays a link.</summary>
    internal static FileEntry Entry(ISftpFile file)
    {
        (string Owner, string Group) owners = FileText.Owners(
            file.Attributes.LongName,
            file.Length,
            file.Attributes.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            file.Attributes.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return new FileEntry(
            file.Name,
            file.IsSymbolicLink ? FileKind.Link
                : file.IsDirectory ? FileKind.Folder
                : file.IsRegularFile ? FileKind.File
                : FileKind.Other,
            file.IsRegularFile ? file.Length : 0,
            file.LastWriteTimeUtc,
            file.Name.StartsWith('.'))
        {
            Details = Details(file.Attributes),
            Permissions = Permissions(file.Attributes),
            Owner = owners.Owner,
            Group = owners.Group,
        };
    }

    /// <summary>Null when the server has no such file. Edits compare the server copy with it (PLAN.md 7.1).</summary>
    public async Task<FileEntry?> FindAsync(string folder, string name, CancellationToken stop = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        SftpFileAttributes attributes;
        try
        {
            attributes = await AskAsync(browsing => browsing.GetAttributesAsync(Join(folder, name), stop), stop: stop).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }

        return new FileEntry(
            name,
            attributes.IsSymbolicLink ? FileKind.Link
                : attributes.IsDirectory ? FileKind.Folder
                : attributes.IsRegularFile ? FileKind.File
                : FileKind.Other,
            attributes.IsRegularFile ? (long)attributes.Size : 0,
            attributes.LastWriteTimeUtc,
            name.StartsWith('.'))
        {
            Details = Details(attributes),
            Permissions = Permissions(attributes),
        };
    }

    /// <summary>The path with every link followed.</summary>
    public Task<string> RealFolderAsync(string folder, CancellationToken stop = default) => AskAsync(browsing => browsing.ResolvePathAsync(folder, stop), stop: stop);

    /// <summary>Whether the resolved path is a folder that is there, including <c>/</c> (PLAN.md 7.1).</summary>
    public async Task<bool> IsFolderAsync(string path)
    {
        try
        {
            SftpFileAttributes attributes = await AskAsync(browsing => browsing.GetAttributesAsync(path, CancellationToken.None)).ConfigureAwait(false);
            return attributes.IsDirectory;
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// The target's kind, size, time and permissions. Links to folders or non-files are skipped. A copy asks on its
    /// <paramref name="own"/> channel.
    /// </summary>
    internal async Task<(FileEntry Entry, string Path)?> ResolveLinkAsync(string remotePath, FileEntry link, Action<CopyProblem> skipped, SftpClient? own = null)
    {
        ArgumentNullException.ThrowIfNull(skipped);
        string target;
        try
        {
            target = await AskAsync(channel => channel.ResolvePathAsync(remotePath, CancellationToken.None), own).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            skipped(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        SftpFileAttributes attributes;
        try
        {
            attributes = await AskAsync(channel => channel.GetAttributesAsync(target, CancellationToken.None), own).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            skipped(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        if (attributes.IsDirectory)
        {
            skipped(new CopyProblem(link.Name, "a link to a folder"));
            return null;
        }

        if (!attributes.IsRegularFile)
        {
            skipped(new CopyProblem(link.Name, "not a file"));
            return null;
        }

        return (link with
        {
            Kind = FileKind.File,
            Size = (long)attributes.Size,
            Changed = attributes.LastWriteTimeUtc,

            // The file's: a link's are open to all, and a save could give them to a restored file.
            Details = Details(attributes),
            Permissions = Permissions(attributes),
        }, target);
    }

    /// <summary>Uses its own channel: a mount that does not answer blocks the SFTP server, and the panes' lists would wait.</summary>
    internal Task<string> LinkTargetAsync(string path) => Task.Run(async () =>
    {
        using SftpClient channel = OpenCopyChannel();
        return await channel.ResolvePathAsync(path, CancellationToken.None).ConfigureAwait(false);
    });

    /// <summary>One round trip on the browsing channel.</summary>
    public Task<TimeSpan> PingAsync() => PingAsync(CancellationToken.None);

    internal async Task<TimeSpan> PingAsync(CancellationToken stop)
    {
        var watch = Stopwatch.StartNew();
        _ = await AskAsync(browsing => browsing.ResolvePathAsync(".", stop), stop: stop).ConfigureAwait(false);
        watch.Stop();
        return watch.Elapsed;
    }

    /// <summary>How long a copy waits for one answer.</summary>
    internal static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(60);

    /// <summary>The caller disposes it.</summary>
    public SftpClient OpenCopyChannel()
    {
        SftpClient channel;
        try
        {
            channel = _client.OpenSftpClient(_client.ConnectionInfo.Timeout, Command.Length > 0 ? Command : null);
        }
        catch (SshException ex) when (HasConnection && Command.Length > 0 && ex is not SshOperationTimeoutException && FilesCommand.Refusal(ex) is { } refusal)
        {
            throw new SshException(refusal, ex);
        }
        catch (SshException ex) when (HasConnection && ex.Message.StartsWith("Failed to open a channel", StringComparison.Ordinal))
        {
            // Callers go by this type. SSH.NET has none of its own and only says how often it tried.
            throw new SshException("the server allows no more channels on this connection · close another file tab or wait for a copy", ex);
        }

        channel.LiteralPaths = true;
        channel.OperationTimeout = AnswerWait;
        return channel;
    }

    /// <summary>The channel's result stands whatever the close says.</summary>
    internal static void LetGo(SftpClient? channel)
    {
        try
        {
            channel?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // The connection is already gone.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SftpClient browsing = _browsing;
        try
        {
            await Task.Run(() => browsing.Dispose()).WaitAsync(Session.CloseWait).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshException or SocketException or InvalidOperationException or IOException or TimeoutException)
        {
            // A dead channel is already gone, and one the server holds goes with the connection.
        }
        finally
        {
            _shared.Release();
        }
    }

    /// <summary>Non-UTF-8 bytes are read as U+FFFD and sent back so. A name can also really hold it and be gone since.</summary>
    internal const string NotFoundByName = "the server does not find it by the name shown, which may not be its real one";

    /// <inheritdoc cref="NotFoundByName"/>
    internal static bool IsNotFoundByName(Exception ex, string name) => ex is SftpPathNotFoundException && name.Contains('\uFFFD');

    /// <summary>Gives a more helpful message where the server's own does not help.</summary>
    internal static string WhyNot(string name, Exception ex) => IsNotFoundByName(ex, name) ? NotFoundByName : ex.Message;

    public async Task RenameAsync(string folder, string name, string newName)
    {
        if (!ServerName(newName))
        {
            throw new IOException("not a name");
        }

        string oldPath = Join(folder, name);
        string newPath = Join(folder, newName);
        try
        {
            if (await AskAsync(browsing => browsing.ExistsAsync(newPath, CancellationToken.None)).ConfigureAwait(false))
            {
                throw new IOException("already there");
            }

            _ = await AskAsync(async browsing =>
            {
                await browsing.RenameFileAsync(oldPath, newPath, CancellationToken.None).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (SshException ex)
        {
            throw new IOException(OneLine(WhyNot(name, ex)), ex);
        }
    }

    public async Task MakeFolderAsync(string folder, string name)
    {
        if (!ServerName(name))
        {
            throw new IOException("not a name");
        }

        string path = Join(folder, name);
        try
        {
            if (await AskAsync(browsing => browsing.ExistsAsync(path, CancellationToken.None)).ConfigureAwait(false))
            {
                throw new IOException("already there");
            }

            _ = await AskAsync(async browsing =>
            {
                await browsing.CreateDirectoryAsync(path, CancellationToken.None).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (SshException ex)
        {
            throw new IOException(OneLine(ex.Message));
        }
    }

    public async Task<(FileEntry Entry, bool Made)> MakeFileAsync(string folder, string name)
    {
        if (!ServerName(name))
        {
            throw new IOException("not a name");
        }

        string path = Join(folder, name);
        string? refused = null;
        try
        {
            // CreateNew is one step on the server, so a file that is already there is never opened.
            _ = await AskAsync(async browsing =>
            {
                await using SftpFileStream made = await browsing.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, CancellationToken.None).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (SshException ex)
        {
            // Many servers only say "Failure" for a name that is taken: what is there tells.
            refused = ex.Message;
        }

        SftpFileAttributes attributes;
        try
        {
            attributes = await AskAsync(browsing => browsing.GetAttributesAsync(path, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (SshException ex)
        {
            throw new IOException(OneLine(refused ?? ex.Message));
        }

        // The link itself, not where it leads.
        if (!attributes.IsRegularFile && !attributes.IsSymbolicLink)
        {
            throw new IOException("already there");
        }

        var entry = new FileEntry(
            name,
            attributes.IsSymbolicLink ? FileKind.Link : FileKind.File,
            attributes.IsRegularFile ? attributes.Size : 0,
            attributes.LastWriteTimeUtc,
            name.StartsWith('.'))
        {
            Details = Details(attributes),
            Permissions = Permissions(attributes),
        };
        return (entry, Made: refused is null);
    }

    private static bool ServerName(string name) => NameProblem(name) is null;

    /// <summary>Why no server can hold this name in a folder; null when it can.</summary>
    internal static string? NameProblem(string name) =>
        name.Length == 0 ? "the name is empty"
        : name is "." or ".." ? "the name is a folder"
        : name.Contains('/') ? "the name has a /"
        : null;

    private static string OneLine(string message)
    {
        string line = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length == 0 ? "the server refused" : line;
    }

    /// <summary>The server's <c>rwxr-xr-x 1000 1000</c>, for <c>ls -l</c>.</summary>
    private static string Details(SftpFileAttributes attributes) =>
        $"{Permissions(attributes)} {attributes.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture)} {attributes.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    internal static string Permissions(SftpFileAttributes attributes) =>
        $"{(attributes.OwnerCanRead ? 'r' : '-')}{(attributes.OwnerCanWrite ? 'w' : '-')}{(attributes.OwnerCanExecute ? 'x' : '-')}" +
        $"{(attributes.GroupCanRead ? 'r' : '-')}{(attributes.GroupCanWrite ? 'w' : '-')}{(attributes.GroupCanExecute ? 'x' : '-')}" +
        $"{(attributes.OthersCanRead ? 'r' : '-')}{(attributes.OthersCanWrite ? 'w' : '-')}{(attributes.OthersCanExecute ? 'x' : '-')}";
}
