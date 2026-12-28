using System.Globalization;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

// What else runs on this connection without another login: a Duplicate's shell,
// the files, and installing a public key.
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
    /// Starts a shared shell's reader, writer and monitor, once. A shared shell
    /// opened for a Duplicate waits for it until that tab has subscribed.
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
    /// A second shell on this session's connection (PLAN.md 3.6): its own pty
    /// and channels, no login and no jump host crossed again. Null with
    /// <paramref name="refusal"/> when the server will not open another. A session
    /// without a shell has asked for one: its copy has none either (PLAN.md 3.16).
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

        // The test seam (PLAN.md 3.6): OpenSSH's MaxSessions refuses the extra
        // shell; the setting forces that answer on a fixture that allows it.
        int max = int.TryParse(Environment.GetEnvironmentVariable("SSH_MAX_SHARED_SHELLS"), out int limit) && limit > 0
            ? limit
            : int.MaxValue;
        if (owner.Count >= max)
        {
            refusal = NoMoreShells;
            return null;
        }

        // Count the new user before the shell opens: once the last other user
        // releases (count 0) the connection is disposed, so a shell opened
        // after that would sit on a connection that is going away (Task 1).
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
    /// Opens the server's files on this session's connection (PLAN.md 7.1): no
    /// login, no jump host crossed again. Blocks while the SFTP channel opens;
    /// call it off the UI thread. Null with <paramref name="refusal"/> when the
    /// server will not offer files.
    /// </summary>
    public RemoteFiles? OpenFiles(out string? refusal) => OpenFiles(FilesCommand, out refusal);

    /// <summary>
    /// The same with a given command, for a file tab that opens its files again: with the rights it had. A command
    /// that fails is a refusal; the server's own SFTP is never asked in its place.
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

        // The file tab counts as a user of the connection before its channel
        // opens, so the last tab on it cannot close it under us.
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
    /// Install Public Key… (PLAN.md 2.3): runs <see cref="PublicKeyInstall.Command"/>
    /// for <paramref name="line"/> over this connection, a command channel of
    /// its own, never typed into the shell. True when it added the line, false
    /// when the key was there already; null with <paramref name="refusal"/>
    /// (the server's first error line) when it could not.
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
