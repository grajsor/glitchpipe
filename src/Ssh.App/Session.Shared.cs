using System.Globalization;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

// What else uses this connection without a new login: a Duplicate's shell, the files and installing a key.
public sealed partial class Session
{
    /// <summary>Raised off the UI thread when another tab on the connection has let go of it: <see cref="SharedCount"/> is lower.</summary>
    public event Action? SharedLeft
    {
        add
        {
            if (_shared is { } shared)
            {
                shared.Left += value;
            }
        }

        remove
        {
            if (_shared is { } shared)
            {
                shared.Left -= value;
            }
        }
    }

    /// <summary>
    /// Starts a shared shell's reader, writer and monitor, once. A Duplicate's shell waits for this until that tab has
    /// subscribed.
    /// </summary>
    public void StartSharedShell()
    {
        if (_client is null || Interlocked.Exchange(ref _shellStarted, 1) != 0)
        {
            return;
        }

        StartShell(_shell);
    }

    /// <summary>
    /// A second shell on this connection (PLAN.md 3.6), with its own pty and channels and no new login or jump. Null
    /// with <paramref name="refusal"/> when the server will not open one. A session without a shell already asked, so
    /// its copy has none either (PLAN.md 3.16).
    /// </summary>
    public Session? OpenSharedShell(uint columns, uint rows, out string? refusal)
    {
        refusal = null;
        SharedClient? owner = _shared;
        SshClient? client = _client;
        if (owner is null || client is not { IsConnected: true })
        {
            refusal = "the connection is gone";
            return null;
        }

        // For tests (PLAN.md 3.6): gives the refusal of OpenSSH's MaxSessions on a server that would allow the shell.
        int max = int.TryParse(Environment.GetEnvironmentVariable("SSH_MAX_SHARED_SHELLS"), out int limit) && limit > 0
            ? limit
            : int.MaxValue;
        if (owner.Count >= max)
        {
            refusal = NoMoreShells;
            return null;
        }

        // Count the new user before the shell opens. When the count reaches 0 the connection is disposed, and a later
        // shell would sit on it.
        if (!owner.TryAdd())
        {
            refusal = "the connection is gone";
            return null;
        }

        var shared = new Session
        {
            _shared = owner,
            _agentCounter = _agentCounter ?? this,
            MayForwardAgent = MayForwardAgent,
            _client = client,
            _options = _options,
            FilesCommand = FilesCommand,
            TerminalType = TerminalType,
            Host = Host,
            Port = Port,
            User = User,
            PassphraseUsed = CopyOf(PassphraseUsed),
            PasswordUsed = CopyOf(PasswordUsed),
            JumpDisplay = JumpDisplay,
            Columns = Math.Max(columns, 1),
            Rows = Math.Max(rows, 1),
            KeyExchangeAlgorithm = KeyExchangeAlgorithm,
            CipherAlgorithm = CipherAlgorithm,
            MacAlgorithm = MacAlgorithm,
            OlderAlgorithms = OlderAlgorithms,
            HostKeyAlgorithm = HostKeyAlgorithm,
            HostKeyFingerprint = HostKeyFingerprint,
            HostKeyId = HostKeyId,
            ServerVersion = ServerVersion,
            CompressionAlgorithm = CompressionAlgorithm,
            AuthenticatedKeyBlob = AuthenticatedKeyBlob,
            _agentAnswered = _agentAnswered,
            _x11Answered = _x11Answered,
            _x11Cookie = _x11Cookie,
        };
        shared._olderJumps.AddRange(_olderJumps);
        try
        {
            if (HasShell)
            {
                shared._shell = shared.OpenShell(client);
                if (!shared.HasShell)
                {
                    refusal = NoMoreShells;
                    owner.Release();
                    return null;
                }

                if (shared.AgentForwarded)
                {
                    owner.ForwardsAgent = true;
                }

                shared.WatchShell(shared._shell);
            }

            return shared;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            refusal = IsLive(client) && ex.Message.StartsWith("Failed to open a channel", StringComparison.Ordinal)
                ? NoMoreShells
                : DescribeRefusal(client, ex);
            owner.Release();
            return null;
        }
    }

    private const string NoMoreShells = "the server allows no more shells on one";

    /// <summary>
    /// Opens the server's files on this connection (PLAN.md 7.1), with no new login or jump. It blocks while the
    /// channel opens, so call it off the UI thread. Null with <paramref name="refusal"/> when the server offers no
    /// files.
    /// </summary>
    public RemoteFiles? OpenFiles(out string? refusal) => OpenFiles(FilesCommand, out refusal);

    /// <summary>
    /// The same with a given command, so that a file tab that reopens its files keeps its rights. A failing command is
    /// a refusal; the server's own SFTP is never used instead.
    /// </summary>
    internal RemoteFiles? OpenFiles(string command, out string? refusal)
    {
        refusal = null;
        SharedClient? owner = _shared;
        SshClient? client = _client;
        if (owner is null || client is not { IsConnected: true })
        {
            refusal = "the connection is gone";
            return null;
        }

        // The file tab counts as a user before its channel opens, so the last tab cannot close the connection under us.
        if (!owner.TryAdd())
        {
            refusal = "the connection is gone";
            return null;
        }
        SftpClient? browsing = null;
        try
        {
            browsing = client.OpenSftpClient(client.ConnectionInfo.Timeout, command.Length > 0 ? command : null);
            browsing.OperationTimeout = TimeSpan.FromSeconds(30);
            return new RemoteFiles(this, owner, client, browsing, command);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            refusal = (command.Length > 0 && client.IsConnected ? Ssh.App.FilesCommand.Refusal(ex) : null) ?? DescribeFilesRefusal(ex, client.IsConnected);
            DisposeQuietly(browsing);
            owner.Release();
            return null;
        }
    }

    /// <summary>
    /// Install Public Key… (PLAN.md 2.3): runs <see cref="PublicKeyInstall.Command"/> on its own command channel, never
    /// in the shell. True means added, false already there. Null means it failed, and <paramref name="refusal"/> has
    /// the server's first error line.
    /// </summary>
    public bool? InstallPublicKey(string line, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(line);
        refusal = null;
        SharedClient? owner = _shared;
        SshClient? client = _client;
        if (owner is null || client is not { IsConnected: true } || !owner.TryAdd())
        {
            refusal = "the connection is gone";
            return null;
        }

        try
        {
            using SshCommand command = client.CreateCommand(PublicKeyInstall.Command(line));
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            string output = command.Execute();
            if (output.Contains(PublicKeyInstall.Added, StringComparison.Ordinal))
            {
                return true;
            }

            if (output.Contains(PublicKeyInstall.Already, StringComparison.Ordinal))
            {
                return false;
            }

            string error = command.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
                ?? $"the command ended with {command.ExitStatus?.ToString(CultureInfo.InvariantCulture) ?? "no status"}";
            refusal = Cut(OneLine(error), MostRefusal);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            refusal = !client.IsConnected || ex is SshConnectionException or SocketException or ObjectDisposedException
                ? "the connection is gone"
                : ex is SshOperationTimeoutException ? "the server did not answer" : Cut(OneLine(ex.Message), MostRefusal);
            return null;
        }
        finally
        {
            owner.Release();
        }
    }
}
