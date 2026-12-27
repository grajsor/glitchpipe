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
    /// <summary>Whether nothing has moved for so long.</summary>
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
                    // Another file had no answer on it; this one goes well.
                    return own;
                }
            }

            if (_copy is { IsConnected: false } ended && _server.HasConnection)
            {
                // The server closed this channel alone: what was asked on it fails, what comes now has another.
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

    /// <summary>Why a file failed that had no answer, or was cut off with the channel another one had none on.</summary>
    private const string NoAnswer = "the server did not answer";

    /// <summary>The server did not answer in time, or the channel was closed under it because it did not answer another.</summary>
    private bool IsSilence(Exception ex)
    {
        ex = ex is IncompleteCopyException { InnerException: { } inner } ? inner : ex;
        return ex is SshOperationTimeoutException or TimeoutException ||
            (_unanswered && ex is InvalidOperationException or SshConnectionException && _server.HasConnection);
    }

    /// <summary>What the status line says of it too.</summary>
    private const string ConnectionLost = "connection lost";

    /// <summary>
    /// The connection went under the current item, and not only its channel. Whoever waits for an answer hears of the end a
    /// moment before the client says it. A refusal, or a failure of this PC, stays the reason, whatever became of the connection.
    /// </summary>
    private bool IsLost(Exception ex) =>
        ex is SshException and not SftpException or InvalidOperationException or System.Net.Sockets.SocketException &&
        CurrentItem.Value is { } state && ItemUsesServer(state.Item) &&
        HasLost(_server);

    private static bool HasLost(RemoteFiles server) => SpinWait.SpinUntil(() => !server.HasConnection, TimeSpan.FromMilliseconds(200));

    /// <summary>Why the current item failed, on one line.</summary>
    private string ReasonOf(Exception ex) =>
        ex is IncompleteCopyException ? OneLine(ex.Message)
        : IsSilence(ex) ? NoAnswer
        : IsLost(ex) ? ConnectionLost
        : OneLine(ex.Message);

    /// <summary>
    /// The words when a name is why the item failed; null for another reason. A name can be too long, also only with the
    /// ending of its part: that is seen by its length, and only once it was refused, as each server says something else to
    /// it and some take more.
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
    /// A server answers a channel's requests one after the other: after one it does not answer nothing comes back there
    /// any more. What the item still has to ask, and whoever comes after it, goes over a new channel. The silent one is
    /// closed at once, or, when other small files are on it, once they have ended or nothing moves
    /// (<see cref="WaitForLanesAsync"/>): a server that does answer side by side finishes them.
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
                // A little less than the wait: the last files may have been asked a little after the first.
                _nothingMoved ??= Environment.TickCount64 - Interlocked.Read(ref _byteAt) > (RemoteFiles.AnswerWait - StopWait).TotalMilliseconds;
            }
        }

        foreach (SftpClient channel in silent)
        {
            CloseChannel(channel);
        }
    }

    /// <summary>
    /// Nothing is under way on the channel any more: silent ones go, and the server is asked for a channel again. The
    /// silence counts toward giving up when no byte moved meanwhile: on a slow line one file waits so long behind the others'.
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
    /// The parts of files that had no answer go when the batch ends, not at once: a server that only paused does what was
    /// asked of it later, and would make a part after its delete. All have one short wait together, as it may still be silent.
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
            // The next batch asks for a channel of its own.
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

                // Not one that another tab writes by now, or that the next copy goes on with.
                using IDisposable? alone = await ClaimPlaceAsync(destination, batch).ConfigureAwait(false);
                if (alone is not null && !_continued.TryGet(PlaceName(destination), out _))
                {
                    await channel.DeleteFileAsync(part, limit.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException or OperationCanceledException)
            {
                // It is not there, or it stays: the next copy of that file replaces it.
            }
        }
    }

    /// <summary>Under <see cref="_channelGate"/>: the next request opens another channel.</summary>
    private void ForgetChannel()
    {
        _copy = null;
        _setsByName = false;
        _knowsWhenClosed = false;
    }

    private async Task PingAsync()
    {
        // The panes' channel may be held by the server: the copy, on its own, does not wait for that.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            _pace.Report(await _server.PingAsync(limit.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // A dead connection ends the copy; the copy itself reports it. Nothing may leave here:
            // the batch is off the queue already, and whoever waits for it would wait for ever.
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
            // A dead channel is already gone. Nothing may leave here: the queue would stop for good, with nobody told.
        }
    }

    /// <summary>
    /// A name's attributes and path, or for a link those of what it points at; the link's own and no path when it
    /// cannot be followed.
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
    /// One name's attributes, or null when it is not there. It asks for the one
    /// name: listing the whole folder for every file was round 1's cost.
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

    /// <summary>Removes a part as the path it is: a planted link goes, its target stays.</summary>
    private async Task DeleteRemoteFileAsync(string path)
    {
        try
        {
            await Channel().DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            // Nothing to remove.
        }
    }

    /// <summary>The connection itself is gone: nothing more can be copied on it.</summary>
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
    /// A refusal or a local disk error leaves the copy channel usable, so the
    /// next file does not pay a new channel (vetting F-3). A cut transfer, a
    /// timeout or a connection error drops it, and so does any failure once a
    /// byte of the item moved (CopyEntryAsync).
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

    /// <summary>How the reason of a copy that left half a file on the server begins.</summary>
    internal const string Incomplete = "incomplete on the server";

    private sealed class IncompleteCopyException(Exception inner, string? why = null)
        : Exception((why ?? Refusal(inner)) is { } reason ? $"{Incomplete} · {reason}" : Incomplete, inner)
    {
        /// <summary>What the server said to it, when that says something.</summary>
        private static string? Refusal(Exception ex) => ex is SftpException refused && !IsBareFailure(refused) ? refused.Message : null;
    }
}
