using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// A file on the server that is open for an upload: making it, its size, time, owner and permissions, and
// writing its bytes.
public sealed partial class CopyQueue
{
    /// <summary>
    /// Makes a part and keeps it open. It is made new, so an existing name, a link included, is never opened. Everything
    /// it gets goes through the open file: by its name, whoever may write in the folder could point that at another file.
    /// </summary>
    private async Task<ServerTarget> CreatePartAsync(string part)
    {
        _continued.Forget(_server.Account, PlaceName(part[..^".shh-part".Length]));
        return new(part, await Channel().OpenUploadAsync(part, FileMode.CreateNew, CancellationToken.None).ConfigureAwait(false), ServerTargetKind.Part);
    }

    /// <summary>
    /// A part for a new file: made without a look first, which saves a request. What is there is removed by its own name
    /// (never a link's target) and the part made once more.
    /// </summary>
    private async Task<ServerTarget> CreatePartAnewAsync(string part)
    {
        if (!_server.IsOpenSsh)
        {
            // It may not know "only a new one", and would open what has the name.
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
        }

        try
        {
            return await CreatePartAsync(part).ConfigureAwait(false);
        }
        catch (SftpException)
        {
            await DeleteRemoteFileAsync(part).ConfigureAwait(false);
            return await CreatePartAsync(part).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the file that is there, without emptying it, and only when it is still the one that was seen.
    /// </summary>
    /// <param name="named">The file itself when <paramref name="path"/> is a link that can be followed.</param>
    /// <param name="seen">Null when nobody could see it: a link that cannot be followed.</param>
    /// <param name="real">What a half file is remembered by.</param>
    private async Task<ServerTarget> OpenSeenAsync(string path, string named, SftpFileAttributes? seen, string real)
    {
        var target = new ServerTarget(
            named,
            await Channel().OpenUploadAsync(path, FileMode.Open, CancellationToken.None).ConfigureAwait(false),
            seen is null ? ServerTargetKind.Link : ServerTargetKind.File);
        try
        {
            if (seen is null)
            {
                return target;
            }

            SftpFileAttributes opened = await AttributesOfAsync(target).ConfigureAwait(false);
            if (IsSameFile(seen, opened))
            {
                return target;
            }

            // A server that empties what is opened for writing alone (Erlang's) did it to this one: then its name still
            // leads to it, as empty and as new.
            if (opened.Size != 0 || !IsSameOwner(seen, opened))
            {
                throw new IOException(ChangedOnServer);
            }

            if (await RemoteAttributesAsync(named).ConfigureAwait(false) is { IsRegularFile: true } now && IsSameFile(now, opened))
            {
                return target;
            }

            if (seen.Size == 0)
            {
                throw new IOException(ChangedOnServer);
            }

            _continued.MarkHalf(real);
            throw new IncompleteCopyException(new IOException(ChangedOnServer));
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static bool IsSameOwner(SftpFileAttributes seen, SftpFileAttributes opened) =>
        (opened.UserId == -1 || opened.UserId == seen.UserId) &&
        (opened.GroupId == -1 || opened.GroupId == seen.GroupId);

    /// <summary>
    /// Compares what the server tells of the open file (what it leaves out reads as -1). Not the mode: a Windows server
    /// makes it up differently for a name and for an open file.
    /// </summary>
    private static bool IsSameFile(SftpFileAttributes seen, SftpFileAttributes opened) =>
        IsSameOwner(seen, opened) &&
        opened.Size == seen.Size &&
        (opened.LastWriteTimeUtc == DateTime.MinValue || opened.LastWriteTimeUtc == seen.LastWriteTimeUtc);

    /// <summary>
    /// A server file being written, through the one that was opened. Once that is closed the rest goes by its name: on a
    /// server that knows a new file only then.
    /// </summary>
    private sealed class ServerTarget(string path, SftpUploadFile file, ServerTargetKind kind) : IDisposable
    {
        public string Path => path;

        public ServerTargetKind Kind => kind;

        /// <summary>Null once it is closed.</summary>
        public SftpUploadFile? Open { get; private set; } = file;

        /// <summary>For one that was closed with its last write: whether the server took its time then. Null when it is still to be set.</summary>
        public bool? TimeKept { get; set; }

        /// <summary>
        /// Writes the whole of it, sets its time and closes it with one wait for all three. Only when each was answered is it
        /// closed here.
        /// </summary>
        /// <returns>Why the server refused the time, which is no failure; null when it took it.</returns>
        public async Task<SftpException?> WriteAndCloseAsync(Stream input, DateTime? changed, IProgress<UploadFileProgressReport> progress)
        {
            SftpException? refused = await Open!.WriteAndCloseAsync(input, 0, changed, progress, CancellationToken.None).ConfigureAwait(false);
            Open = null;
            return refused;
        }

        /// <summary>Closes it, when it still is open, and throws what the server says to that.</summary>
        public async Task CloseAsync()
        {
            if (Open is { } open)
            {
                Open = null;
                try
                {
                    await open.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (SftpException ex) when (IsBareFailure(ex))
                {
                    // A full disk or a used-up quota often shows only now.
                    throw CouldNotWrite(ex);
                }
            }
        }

        public void Dispose()
        {
            Open?.Dispose();
            Open = null;
        }
    }

    private enum ServerTargetKind
    {
        /// <summary>A part this copy made.</summary>
        Part,

        /// <summary>A plain file that was there.</summary>
        File,

        /// <summary>Behind a link that the server does not follow for us: the link's name is all there is.</summary>
        Link,
    }

    /// <summary>
    /// Whether an open part has to be closed before the server knows it. OpenSSH answers for the file that is open: from
    /// it "no such file" means that something happened to the part, and it is not looked for by name.
    /// </summary>
    private bool KnowsWhenClosed(ServerTarget target) => target.Kind == ServerTargetKind.Part && !_server.IsOpenSsh;

    /// <summary>A name's attributes, for what cannot be done on the open file: only of a plain file, or of the link it was from the start.</summary>
    private async Task<SftpFileAttributes> NamedAsync(ServerTarget target) =>
        await RemoteAttributesAsync(target.Path).ConfigureAwait(false) is { } named &&
            (named.IsRegularFile || (named.IsSymbolicLink && target.Kind == ServerTargetKind.Link))
            ? named
            : throw new IOException(ChangedOnServer);

    /// <summary>An open file's attributes; those of its name from a server that tells none of an open file.</summary>
    private async Task<SftpFileAttributes> AttributesOfAsync(ServerTarget target)
    {
        if (_knowsWhenClosed && target.Kind == ServerTargetKind.Part)
        {
            await target.CloseAsync().ConfigureAwait(false);
        }

        if (target.Open is { } open)
        {
            try
            {
                Interlocked.Increment(ref _serverRequests);
                SftpFileAttributes opened = await open.GetAttributesAsync(CancellationToken.None).ConfigureAwait(false);
                if (opened.Size >= 0)
                {
                    return opened;
                }
            }
            catch (SftpPathNotFoundException) when (KnowsWhenClosed(target))
            {
                await target.CloseAsync().ConfigureAwait(false);
                _knowsWhenClosed = true;
            }
            catch (SftpException ex) when (ex.StatusCode is StatusCode.OperationUnsupported or StatusCode.Failure)
            {
                // By name, below.
            }
        }

        return await NamedAsync(target).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets something on an open file. A server that refuses that is asked by name, once the name is seen to be a plain
    /// file; one that does not know the request at all, for as long as the channel lives. A plain "permission denied" is
    /// about the file, and stands.
    /// </summary>
    private async Task SetAsync(ServerTarget target, Func<SftpUploadFile, Task> onFile, Action<SftpFileAttributes> change)
    {
        if (_knowsWhenClosed && target.Kind == ServerTargetKind.Part)
        {
            await target.CloseAsync().ConfigureAwait(false);
        }

        bool unknown = false;
        if (target.Open is { } open && !_setsByName)
        {
            try
            {
                Interlocked.Increment(ref _serverRequests);
                await onFile(open).ConfigureAwait(false);
                return;
            }
            catch (SftpPathNotFoundException) when (KnowsWhenClosed(target))
            {
                await target.CloseAsync().ConfigureAwait(false);
                _knowsWhenClosed = true;
            }
            catch (SftpException ex) when (ex.StatusCode is StatusCode.OperationUnsupported or StatusCode.Failure)
            {
                unknown = ex.StatusCode == StatusCode.OperationUnsupported;
            }
        }

        SftpFileAttributes named = await NamedAsync(target).ConfigureAwait(false);
        if (named.IsSymbolicLink)
        {
            // Only what differs is sent, and a link's own size and mode are not those of the file behind it.
            named = await AttributesOfAsync(target).ConfigureAwait(false);
        }

        change(named);
        Channel().SetAttributes(target.Path, named);
        _setsByName |= unknown;
    }

    /// <summary>Sets the changed time. A server that refuses it has the file all the same (PLAN.md 7.1).</summary>
    /// <param name="asked">Called once the open file's time is asked for, before the answer; not when it goes by name.</param>
    /// <returns><see langword="false"/> when it refused.</returns>
    private async Task<bool> SetTimeAsync(ServerTarget target, DateTime changed, Action? asked = null)
    {
        if (changed == DateTime.MinValue)
        {
            return true; // not told by the server it comes from
        }

        try
        {
            await SetAsync(
                target,
                open =>
                {
                    Task setting = open.SetLastWriteTimeUtcAsync(WithinSftp(changed), CancellationToken.None);
                    asked?.Invoke();
                    return setting;
                },
                named => Stamp(named, changed)).ConfigureAwait(false);
            return true;
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Sets a new file's changed time and closes it. OpenSSH does what it is asked in the order it is asked, so there the
    /// close goes right behind the time, and both cost one wait. The time comes first in what is told, too: why it failed
    /// is the reason, and a refused one is no failure.
    /// </summary>
    /// <returns><see langword="false"/> when the server refused the time.</returns>
    private async Task<bool> SetTimeAndCloseAsync(ServerTarget target, DateTime changed)
    {
        Task? closing = null;
        bool timeKept = await SetTimeAsync(target, changed, _server.IsOpenSsh ? () => LetGo(closing = target.CloseAsync()) : null).ConfigureAwait(false);
        await (closing ?? target.CloseAsync()).ConfigureAwait(false);
        return timeKept;
    }

    /// <summary>Another failure may come first, and then nobody waits for this one.</summary>
    private static void LetGo(Task task) =>
        _ = task.ContinueWith(static left => _ = left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>The server does not do it, for this file or at all. "No such file" is none: something happened to the file then.</summary>
    private static bool IsRefusal(SftpException ex) =>
        ex.StatusCode is StatusCode.PermissionDenied or StatusCode.Failure or StatusCode.OperationUnsupported;

    private Task SetLengthAsync(ServerTarget target, long length) =>
        SetAsync(target, open => open.SetLengthAsync(length, CancellationToken.None), named => named.Size = length);

    /// <summary>
    /// A server may say yes to a new length and leave the old one: a file written in place that was longer has the old
    /// one's end then. Behind a link nobody followed, the server may not be able to tell.
    /// </summary>
    private async Task EnsureLengthAsync(ServerTarget target, SftpFileAttributes there, long written)
    {
        if ((target.Kind == ServerTargetKind.Link || there.Size > written) &&
            await AttributesOfAsync(target).ConfigureAwait(false) is { IsSymbolicLink: false } now && now.Size != written)
        {
            throw new IOException("the server did not shorten it");
        }
    }

    /// <summary>Permissions, and the time when there is one, in one request.</summary>
    /// <param name="now">The open file's attributes; only what differs from them is sent.</param>
    private Task SetAttributesAsync(ServerTarget target, SftpFileAttributes now, short mode, DateTime? changed = null)
    {
        void Change(SftpFileAttributes attributes)
        {
            attributes.SetPermissions(mode);
            if (changed is { } value)
            {
                Stamp(attributes, value);
            }
        }

        return SetAsync(
            target,
            open =>
            {
                Change(now);
                return open.SetAttributesAsync(now, CancellationToken.None);
            },
            Change);
    }

    /// <summary>
    /// A finished part's permissions and time, in one request. A server that refuses the time has the file all the same,
    /// but with no other permissions than these: they are looked at again then.
    /// </summary>
    /// <returns><see langword="false"/> when the time was refused.</returns>
    private async Task<bool> FinishPartAsync(ServerTarget part, SftpFileAttributes now, short mode, DateTime changed)
    {
        try
        {
            await SetAttributesAsync(part, now, mode, changed).ConfigureAwait(false);
            return true;
        }
        catch (SftpException ex) when (IsRefusal(ex))
        {
            // Which of the two it was, the part itself tells.
        }

        SftpFileAttributes left = await AttributesOfAsync(part).ConfigureAwait(false);
        if (ModeOf(left) != mode)
        {
            await SetAttributesAsync(part, left, mode).ConfigureAwait(false);
        }

        return changed == DateTime.MinValue;
    }

    /// <summary>SFTP sets both times or none. One that the other server does not tell is not set.</summary>
    private static void Stamp(SftpFileAttributes attributes, DateTime changed)
    {
        if (changed != DateTime.MinValue)
        {
            attributes.LastAccessTimeUtc = DateTime.UtcNow;
            attributes.LastWriteTimeUtc = WithinSftp(changed);
        }
    }

    /// <summary>The nearest time that SFTP can hold, in 32 bits from 1970 on: another one would arrive as one of a wrong year.</summary>
    private static DateTime WithinSftp(DateTime changed) =>
        changed < DateTime.UnixEpoch ? DateTime.UnixEpoch : changed > s_lastTime ? s_lastTime : changed;

    /// <summary>Writes the rest of a stream into a file on the server, as fast as the connection confirms.</summary>
    /// <param name="closesWith">For the whole of a small new file: its changed time, with which it is closed right behind the last byte.</param>
    private async Task WriteFromAsync(ServerTarget target, PacedStream paced, long offset, IProgress<UploadFileProgressReport> progress, DateTime? closesWith = null)
    {
        Interlocked.Increment(ref _sending);
        if (paced.Share is { } share)
        {
            progress = new SharedProgress(share, progress);
        }

        try
        {
            if (closesWith is { } changed)
            {
                Interlocked.Increment(ref _serverRequests);
                SftpException? refused = await target.WriteAndCloseAsync(paced, changed == DateTime.MinValue ? null : WithinSftp(changed), progress).ConfigureAwait(false);

                // As in SetAsync: "permission denied" stands, any other refusal is asked again by name.
                target.TimeKept = refused is null ? true : refused.StatusCode == StatusCode.PermissionDenied ? false : null;
                _setsByName |= refused?.StatusCode == StatusCode.OperationUnsupported;
                return;
            }

            await (target.Open is { } open
                ? open.WriteFromAsync(paced, offset, progress, CancellationToken.None)
                : Channel().UploadFileAsync(paced, target.Path, canOverride: true, progress, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (paced.ReadFailed || IsSilence(ex))
        {
            LeaveIfSilent(ex);
            if (paced.ReadFailed)
            {
                FailsOfSource();
            }

            throw;
        }
        catch (SftpException ex) when (paced.WasRead && IsBareFailure(ex))
        {
            // Also for the first bytes: the file is open, so it is not that the user may not write it.
            throw CouldNotWrite(ex);
        }
        finally
        {
            Interlocked.Decrement(ref _sending);
            paced.Share?.End();
            MarkMovedIf(paced);
        }
    }

    /// <summary>The server's answer to whatever SFTP has no code for: the word "Failure", or no word at all.</summary>
    private static bool IsBareFailure(SftpException ex) =>
        ex.StatusCode == StatusCode.Failure &&
        (string.Equals(ex.Message, "Failure", StringComparison.OrdinalIgnoreCase) || ex.Message == s_failureWithoutText);

    /// <summary>The same refusal in words that help; it stays the kind of failure it is, which decides what becomes of the part.</summary>
    private static SftpException CouldNotWrite(Exception ex) => new(StatusCode.Failure, FileWords.CouldNotWrite, ex);

    /// <summary>Gives the new part the old file's permissions, owner and group in one request; false when the server refuses.</summary>
    private async Task<bool> AdoptIdentityAsync(ServerTarget part, SftpFileAttributes made, SftpFileAttributes found)
    {
        (int user, int group) = (made.UserId, made.GroupId);
        if (user == found.UserId && group == found.GroupId && ModeOf(made) == ModeOf(found))
        {
            return true;
        }

        void Change(SftpFileAttributes attributes)
        {
            attributes.SetPermissions(ModeOf(found));
            attributes.UserId = found.UserId;
            attributes.GroupId = found.GroupId;
        }

        try
        {
            await SetAsync(
                part,
                open =>
                {
                    Change(made);
                    return open.SetAttributesAsync(made, CancellationToken.None);
                },
                Change).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SftpException or NotSupportedException)
        {
            // Only root may give a file away: the old file keeps its owner
            // because it is written into instead.
            return false;
        }
        finally
        {
            // Not sent again with the permissions after the upload: a new owner clears the setuid bits.
            made.UserId = user;
            made.GroupId = group;
        }
    }

    /// <summary>The old file's permission bits as <see cref="Renci.SshNet.SftpClient.ChangePermissions"/> takes them.</summary>
    private static short ModeOf(SftpFileAttributes found)
    {
        int mode = (found.IsUIDBitSet ? 4000 : 0) + (found.IsGroupIDBitSet ? 2000 : 0) + (found.IsStickyBitSet ? 1000 : 0) +
            (found.OwnerCanRead ? 400 : 0) + (found.OwnerCanWrite ? 200 : 0) + (found.OwnerCanExecute ? 100 : 0) +
            (found.GroupCanRead ? 40 : 0) + (found.GroupCanWrite ? 20 : 0) + (found.GroupCanExecute ? 10 : 0) +
            (found.OthersCanRead ? 4 : 0) + (found.OthersCanWrite ? 2 : 0) + (found.OthersCanExecute ? 1 : 0);
        return (short)mode;
    }

    /// <summary>A list's <c>rwxr-x---</c> in the same form.</summary>
    private static short ModeOf(string permissions)
    {
        int mode = 0;
        for (int i = 0; i < 9; i += 3)
        {
            mode = (mode * 10) + (permissions[i] == 'r' ? 4 : 0) + (permissions[i + 1] == 'w' ? 2 : 0) + (permissions[i + 2] == 'x' ? 1 : 0);
        }

        return (short)mode;
    }
}
