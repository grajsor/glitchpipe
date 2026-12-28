using System.IO;
using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// The copy channel: opening and closing it, a server that does not answer, what a failure means and says,
// and the small requests every copy makes.
public sealed partial class CopyQueue
{
    private bool IsQuiet(TimeSpan time) => Environment.TickCount64 - Interlocked.Read(ref _movedAt) > time.TotalMilliseconds;

    private void Moved() => Interlocked.Exchange(ref _movedAt, Environment.TickCount64);

    private SftpClient Channel()
    {
        Interlocked.Increment(ref _serverRequests);
        return OpenChannel();
    }

    private SftpClient OpenChannel()
    {
        ItemState? item = CurrentItem.Value;
        lock (_channelGate)
        {
            if (item?.Silence is null)
            {
                Moved();
                if (item?.Channel is { } own && _silent.Contains(own))
                {
                    // Another file had no answer on this channel, but this one goes well on it.
                    return own;
                }
            }

            if (_copy is { IsConnected: false } ended && _server.HasConnection)
            {
                // The server closed only this channel: what was asked on it fails, and new requests get another one.
                ForgetChannel();
                _ = Task.Run(() => CloseChannel(ended));
            }

            _noChannel?.Throw();
            if (_copy is null)
            {
                try
                {
                    _copy = _server.OpenCopyChannel();
                    _copy.BufferSize = ReadBlock;
                }
                catch (Exception ex)
                {
                    _noChannel = ExceptionDispatchInfo.Capture(ex);
                    _unanswered = true;
                    throw;
                }
            }

            item?.Channel = _copy;
            return _copy;
        }
    }

    /// <summary>For a file that had no answer, or was cut off with the channel on which another file had none.</summary>
    private const string NoAnswer = "the server did not answer";

    /// <summary>The server did not answer in time, or the channel was closed because it did not answer another request.</summary>
    private bool IsSilence(Exception ex)
    {
        ex = ex is IncompleteCopyException { InnerException: { } inner } ? inner : ex;
        return ex is SshOperationTimeoutException or TimeoutException ||
            (_unanswered && ex is InvalidOperationException or SshConnectionException && _server.HasConnection);
    }

    /// <summary>What the status line says of it too.</summary>
    private const string ConnectionLost = "connection lost";

    /// <summary>
    /// The whole connection was lost, not only the channel; a waiter learns of it just before the client says so. A
    /// refusal or local failure stays the reason.
    /// </summary>
    private bool IsLost(Exception ex) =>
        ex is SshException and not SftpException or InvalidOperationException or System.Net.Sockets.SocketException &&
        CurrentItem.Value is { } state && ItemUsesServer(state.Item) &&
        HasLost(_server);

    private static bool HasLost(RemoteFiles server) => SpinWait.SpinUntil(() => !server.HasConnection, TimeSpan.FromMilliseconds(200));

    private string ReasonOf(Exception ex) =>
        ex is IncompleteCopyException ? OneLine(ex.Message)
        : IsSilence(ex) ? NoAnswer
        : IsLost(ex) ? ConnectionLost
        : OneLine(ex.Message);

    /// <summary>
    /// The reason when a name made the item fail, else null. Length is checked only after a refusal, as servers word it
    /// differently and some allow more. The part's ending can make a name too long.
    /// </summary>
    private static string? NameRefused(Exception ex, CopyItem item, bool moved)
    {
        if (item.Direction is CopyDirection.ToHere or CopyDirection.OnServer && RemoteFiles.IsNotFoundByName(ex, item.Entry.Name))
        {
            return RemoteFiles.NotFoundByName;
        }

        bool here = item.Direction is CopyDirection.ToHere or CopyDirection.OnThisPc;
        bool refused = here ? OneLine(ex.Message) is FileWords.NoSuchName or FileWords.PathTooLong : ex is SftpException and not SftpPermissionDeniedException;
        if (moved || !refused || item.Work == FileWork.Delete)
        {
            return null;
        }

        // Windows counts characters, on a server too.
        bool characters = here || ServerPathCase(item.ToFolder) == StringComparison.OrdinalIgnoreCase;
        string name = item.ToName ?? item.Entry.Name;
        int most = item.Entry.Kind == FileKind.Folder ? 255 : 255 - ".shh-part".Length;
        return (characters ? name.Length : System.Text.Encoding.UTF8.GetByteCount(name)) > most
            ? $"the name is too long: {most} {(characters ? "characters" : "bytes")} at most"
            : null;
    }

    private string OriginalNotRemoved(Exception ex) => $"copied, but the original could not be removed: {ReasonOf(ex)}";

    /// <summary>
    /// A server answers a channel's requests in order, so after an unanswered one nothing more comes back. Later
    /// requests use a new channel. The silent one closes at once, or, if other small files use it, when they end or
    /// nothing moves (<see cref="WaitForLanesAsync"/>): a server that answers in parallel finishes them.
    /// </summary>
    private void LeaveIfSilent(Exception ex)
    {
        ex = ex is IncompleteCopyException { InnerException: { } inner } ? inner : ex;
        if (CurrentItem.Value is not { } item || ReferenceEquals(item.Silence, ex) || !IsSilence(ex))
        {
            return;
        }

        item.Silence = ex;
        LeaveChannel(item);
        if (!InLane.Value)
        {
            CloseSilent();
        }
    }

    /// <param name="by">Who had no answer; null: nobody has moved anything.</param>
    private void LeaveChannel(ItemState? by = null)
    {
        lock (_channelGate)
        {
            _unanswered = true;
            if (_copy is not null && (by is null || ReferenceEquals(_copy, by.Channel)))
            {
                _silent.Add(_copy);
                ForgetChannel();
            }
        }
    }

    private void CloseSilent()
    {
        SftpClient[] silent;
        lock (_channelGate)
        {
            silent = [.. _silent];
            _silent.Clear();
            if (_unanswered)
            {
                // A little less than the full wait, because the last files may have been asked a little after the
                // first.
                _nothingMoved ??= Environment.TickCount64 - Interlocked.Read(ref _byteAt) > (RemoteFiles.AnswerWait - StopWait).TotalMilliseconds;
            }
        }

        foreach (SftpClient channel in silent)
        {
            CloseChannel(channel);
        }
    }

    /// <summary>
    /// Closes silent channels and allows a new one. The silence counts toward giving up only if no byte moved: on a
    /// slow line one file can wait that long behind the others.
    /// </summary>
    private void EndSilence(Batch batch)
    {
        if (!_unanswered)
        {
            return;
        }

        CloseSilent();
        lock (_channelGate)
        {
            if (_noChannel is not null || _nothingMoved == true)
            {
                batch.NotAnswered();
            }
            else
            {
                batch.Answered();
            }

            _noChannel = null;
            _nothingMoved = null;
            _unanswered = false;
        }
    }

    /// <summary>
    /// Parts of unanswered files are removed when the batch ends: a paused server acts later and could make a part
    /// after its delete. They share one short wait.
    /// </summary>
    private async Task RemovePartsLeftAsync(Batch batch)
    {
        string[] parts = [.. _partsLeft.Distinct()];
        _partsLeft.Clear();
        if (parts.Length == 0 || !_server.HasConnection)
        {
            return;
        }

        using var limit = new CancellationTokenSource();
        await Task.WhenAll(parts.Select(RemoveAsync)).ConfigureAwait(false);
        if (_unanswered || limit.IsCancellationRequested)
        {
            // The next batch opens a channel of its own.
            DropChannel();
            _nothingMoved = null;
            _unanswered = false;
        }

        async Task RemoveAsync(string part)
        {
            string destination = part[..^".shh-part".Length];
            try
            {
                SftpClient channel = Channel();
                limit.CancelAfter(StopWait);

                // Not a part that another tab is writing, or that the next copy will continue.
                using IDisposable? alone = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
                if (alone is not null && !_continued.TryGet(PlaceName(destination), out _))
                {
                    await channel.DeleteFileAsync(part, limit.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException or OperationCanceledException)
            {
                // It is not there, or it stays, and the next copy of that file replaces it.
            }
        }
    }

    /// <summary>Call this under <see cref="_channelGate"/>. The next request opens another channel.</summary>
    private void ForgetChannel()
    {
        _copy = null;
        _setsByName = false;
        _knowsWhenClosed = false;
    }

    private async Task PingAsync()
    {
        // The server may be holding the panes' channel, and the copy does not wait long for it.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            _pace.Report(await _server.PingAsync(limit.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A dead connection is reported by the copy itself. Nothing may escape here: the batch is off the queue
            // already, and whoever waits for it would wait for ever.
        }
    }

    private void DropChannel()
    {
        SftpClient? copy;
        lock (_channelGate)
        {
            copy = _copy;
            _noChannel = null;
            ForgetChannel();
        }

        CloseSilent();
        CloseChannel(copy);
    }

    private static void CloseChannel(SftpClient? channel)
    {
        try
        {
            channel?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A dead channel is already gone. Nothing may escape here, or the queue stops for good and nobody is told.
        }
    }

    /// <summary>
    /// For a link, these are the target's. If the link cannot be followed, they are the link's own, and the path is
    /// null.
    /// </summary>
    private async Task<(SftpFileAttributes Attributes, string? Path)> BehindLinkAsync(string path, SftpFileAttributes found)
    {
        if (!found.IsSymbolicLink)
        {
            return (found, path);
        }

        try
        {
            string target = await Channel().ResolvePathAsync(path, CancellationToken.None).ConfigureAwait(false);
            return await RemoteAttributesAsync(target).ConfigureAwait(false) is { IsSymbolicLink: false } there ? (there, target) : (found, null);
        }
        catch (SshException)
        {
            return (found, null);
        }
    }

    /// <summary>
    /// Null when the name is not there. It asks for one name only, because listing the whole folder for every file
    /// costs too much.
    /// </summary>
    private async Task<SftpFileAttributes?> RemoteAttributesAsync(string path)
    {
        try
        {
            return await Channel().GetAttributesAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Deletes the path itself: a planted link is removed and its target stays.</summary>
    private async Task DeleteRemoteFileAsync(string path)
    {
        try
        {
            await Channel().DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
        }
    }

    /// <summary>Nothing more can be copied on this connection.</summary>
    private bool IsGone(Exception ex, CopyItem? item = null)
    {
        if (item is not null && !ItemUsesServer(item))
        {
            return false;
        }

        if (ex is IncompleteCopyException { InnerException: { } inner })
        {
            ex = inner;
        }

        return !_server.HasConnection || (ex is SshConnectionException or ObjectDisposedException && !_unanswered);
    }

    /// <summary>
    /// A refusal or local disk error keeps the channel, saving a new one. A cut transfer, timeout or connection error
    /// drops it, as does any failure after a byte moved (CopyEntryAsync).
    /// </summary>
    private bool KeepsChannel(Exception ex, CopyItem? item = null) =>
        !IsGone(ex, item) &&
        ex is not (IncompleteCopyException or SshOperationTimeoutException or TimeoutException) &&
        ex is SftpPermissionDeniedException or SftpPathNotFoundException or IOException or UnauthorizedAccessException;

    private static string OneLine(string message)
    {
        string line = FileWords.Reason(message);
        return line.Length == 0 ? "the copy failed" : line;
    }

    /// <summary>How the reason begins when half a file is left on the server.</summary>
    internal const string Incomplete = "incomplete on the server";

    private sealed class IncompleteCopyException(Exception inner, string? why = null)
        : Exception((why ?? Refusal(inner)) is { } reason ? $"{Incomplete} · {reason}" : Incomplete, inner)
    {
        /// <summary>The server's message, if it says anything.</summary>
        private static string? Refusal(Exception ex) => ex is SftpException refused && !IsBareFailure(refused) ? refused.Message : null;
    }
}
