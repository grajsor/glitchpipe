using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Ssh.App;

// A server file open for an upload: making it, setting its attributes and writing it.
public sealed partial class CopyQueue
{
    /// <summary>
    /// Makes a part and keeps it open. It is created new, so an existing name, even a link, is never opened. Everything
    /// is set through the handle, because by name someone with folder access could redirect it.
    /// </summary>
    private async Task<ServerTarget> CreatePartAsync(string part)
    {
        _continued.Forget(_server.Account, PlaceName(part[..^".shh-part".Length]));
        return new(part, await Channel().OpenUploadAsync(part, FileMode.CreateNew, CancellationToken.None).ConfigureAwait(false), ServerTargetKind.Part);
    }

    /// <summary>
    /// Makes a new file's part without looking first, which saves a request. An existing entry is removed by its own
    /// name (never a link's target) and it is tried once more.
    /// </summary>
    private async Task<ServerTarget> CreatePartAnewAsync(string part)
    {
        if (!_server.IsOpenSsh)
        {
            // The server may not support "create only if new" and would open the existing file.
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

    /// <summary>Opens the existing file without emptying it, and only if it is still the one that was seen.</summary>
    /// <param name="named">The target file, if <paramref name="path"/> is a link that can be followed.</param>
    /// <param name="seen">Null for a link that cannot be followed.</param>
    /// <param name="real">The key a half file is remembered by.</param>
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

            // A server that empties a file opened only for writing (Erlang's) may have just emptied this one: the name
            // then still leads to it, just as empty and new.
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
    /// A missing field of the open file reads as -1. The mode is not compared, because Windows servers report it
    /// differently by name and by handle.
    /// </summary>
    private static bool IsSameFile(SftpFileAttributes seen, SftpFileAttributes opened) =>
        IsSameOwner(seen, opened) &&
        opened.Size == seen.Size &&
        (opened.LastWriteTimeUtc == DateTime.MinValue || opened.LastWriteTimeUtc == seen.LastWriteTimeUtc);

    /// <summary>
    /// A server file written through its open handle. After the close the rest goes by name, for servers that know a
    /// new file only then.
    /// </summary>
    private sealed class ServerTarget(string path, SftpUploadFile file, ServerTargetKind kind) : IDisposable
    {
        public string Path => path;

        public ServerTargetKind Kind => kind;

        /// <summary>Null once closed.</summary>
        public SftpUploadFile? Open { get; private set; } = file;

        /// <summary>For a file closed with its last write: whether the server took its time. Null if the time is still to be set.</summary>
        public bool? TimeKept { get; set; }

        /// <summary>
        /// Writes the whole file, sets its time and closes it, with one wait for all three. It counts as closed only if
        /// all were answered.
        /// </summary>
        /// <returns>The server's refusal of the time, which is not a failure; null if it took it.</returns>
        public async Task<SftpException?> WriteAndCloseAsync(Stream input, DateTime? changed, IProgress<UploadFileProgressReport> progress)
        {
            SftpException? refused = await Open!.WriteAndCloseAsync(input, 0, changed, progress, CancellationToken.None).ConfigureAwait(false);
            Open = null;
            return refused;
        }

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
                    // Full disk or quota often shows only here.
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
        /// <summary>A part that this copy made.</summary>
        Part,

        /// <summary>Existing plain file.</summary>
        File,

        /// <summary>A link the server will not follow: only its name is known.</summary>
        Link,
    }

    /// <summary>
    /// Whether an open part must be closed before the server knows it. OpenSSH answers for the handle, so its "no such
    /// file" means the part was disturbed, and it is not looked up by name.
    /// </summary>
    private bool KnowsWhenClosed(ServerTarget target) => target.Kind == ServerTargetKind.Part && !_server.IsOpenSsh;

    /// <summary>
    /// A name's attributes, for what cannot be done on the open file: only for a plain file, or a link that was one
    /// from the start.
    /// </summary>
    private async Task<SftpFileAttributes> NamedAsync(ServerTarget target) =>
        await RemoteAttributesAsync(target.Path).ConfigureAwait(false) is { } named &&
            (named.IsRegularFile || (named.IsSymbolicLink && target.Kind == ServerTargetKind.Link))
            ? named
            : throw new IOException(ChangedOnServer);

    /// <summary>The open file's attributes, or those of its name if the server tells nothing about open files.</summary>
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
                // Fall back to the name.
            }
        }

        return await NamedAsync(target).ConfigureAwait(false);
    }

    /// <summary>
    /// If the server refuses by handle, sets by name after checking it is a plain file; if it does not know the
    /// request, names are used for the rest of the channel. "Permission denied" is about the file and stands.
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
            // Only what differs is sent, and a link's own size and mode are not those of its target.
            named = await AttributesOfAsync(target).ConfigureAwait(false);
        }

        change(named);
        Channel().SetAttributes(target.Path, named);
        _setsByName |= unknown;
    }

    /// <summary>Sets the changed time. A refused time still leaves the file (PLAN.md 7.1).</summary>
    /// <param name="asked">Called after the request by handle is sent, before the answer; not when set by name.</param>
    /// <returns><see langword="false"/> when the server refused.</returns>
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
    /// Sets a new file's time and closes it. OpenSSH works in order, so the close can follow at once, for one wait. The
    /// time's answer is read first: its failure is the reason, and a refusal is none.
    /// </summary>
    /// <returns><see langword="false"/> when the server refused the time.</returns>
    private async Task<bool> SetTimeAndCloseAsync(ServerTarget target, DateTime changed)
    {
        Task? closing = null;
        bool timeKept = await SetTimeAsync(target, changed, _server.IsOpenSsh ? () => LetGo(closing = target.CloseAsync()) : null).ConfigureAwait(false);
        await (closing ?? target.CloseAsync()).ConfigureAwait(false);
        return timeKept;
    }

    /// <summary>Observes the exception in case nobody waits for the task.</summary>
    private static void LetGo(Task task) =>
        _ = task.ContinueWith(static left => _ = left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>
    /// The server does not do it, for this file or at all. "No such file" is not such a refusal: something happened to
    /// the file then.
    /// </summary>
    private static bool IsRefusal(SftpException ex) =>
        ex.StatusCode is StatusCode.PermissionDenied or StatusCode.Failure or StatusCode.OperationUnsupported;

    private Task SetLengthAsync(ServerTarget target, long length) =>
        SetAsync(target, open => open.SetLengthAsync(length, CancellationToken.None), named => named.Size = length);

    /// <summary>
    /// A server may accept a new length but keep the old one, leaving the old tail. Behind an unfollowed link it may
    /// not be able to tell.
    /// </summary>
    private async Task EnsureLengthAsync(ServerTarget target, SftpFileAttributes there, long written)
    {
        if ((target.Kind == ServerTargetKind.Link || there.Size > written) &&
            await AttributesOfAsync(target).ConfigureAwait(false) is { IsSymbolicLink: false } now && now.Size != written)
        {
            throw new IOException("the server did not shorten it");
        }
    }

    /// <summary>Permissions, and the time if there is one, in one request.</summary>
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
    /// Sets a finished part's permissions and time in one request. If the time is refused, the permissions are checked
    /// again, as they must be exactly these.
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
            // The part itself tells which of the two was refused.
        }

        SftpFileAttributes left = await AttributesOfAsync(part).ConfigureAwait(false);
        if (ModeOf(left) != mode)
        {
            await SetAttributesAsync(part, left, mode).ConfigureAwait(false);
        }

        return changed == DateTime.MinValue;
    }

    /// <summary>SFTP sets both times or neither. A time the server does not tell is not set.</summary>
    private static void Stamp(SftpFileAttributes attributes, DateTime changed)
    {
        if (changed != DateTime.MinValue)
        {
            attributes.LastAccessTimeUtc = DateTime.UtcNow;
            attributes.LastWriteTimeUtc = WithinSftp(changed);
        }
    }

    /// <summary>The nearest time SFTP can hold (32 bits from 1970); any other would arrive with a wrong year.</summary>
    private static DateTime WithinSftp(DateTime changed) =>
        changed < DateTime.UnixEpoch ? DateTime.UnixEpoch : changed > s_lastTime ? s_lastTime : changed;

    /// <summary>Writes the rest of a stream into a server file, as fast as the connection confirms.</summary>
    /// <param name="closesWith">For a whole small new file: its changed time, set as it is closed right behind the last
    /// byte.</param>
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

                // As in SetAsync: "permission denied" stands, and any other refusal is retried by name.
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
            // Even for the first bytes this is not a permission problem, because the file is already open.
            throw CouldNotWrite(ex);
        }
        finally
        {
            Interlocked.Decrement(ref _sending);
            paced.Share?.End();
            MarkMovedIf(paced);
        }
    }

    /// <summary>The server's answer when SFTP has no code for it: "Failure" or no text.</summary>
    private static bool IsBareFailure(SftpException ex) =>
        ex.StatusCode == StatusCode.Failure &&
        (string.Equals(ex.Message, "Failure", StringComparison.OrdinalIgnoreCase) || ex.Message == s_failureWithoutText);

    /// <summary>The same refusal in better words. It stays the same kind of failure, which decides what becomes of the part.</summary>
    private static SftpException CouldNotWrite(Exception ex) => new(StatusCode.Failure, FileWords.CouldNotWrite, ex);

    /// <summary>Gives the new part the old file's permissions, owner and group in one request; false if the server refuses.</summary>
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
            // Only root can give a file away, so the old file is written into and keeps its owner.
            return false;
        }
        finally
        {
            // Not sent again after the upload, because a change of owner clears the setuid bits.
            made.UserId = user;
            made.GroupId = group;
        }
    }

    /// <summary>The permission bits as <see cref="Renci.SshNet.SftpClient.ChangePermissions"/> takes them.</summary>
    private static short ModeOf(SftpFileAttributes found)
    {
        int mode = (found.IsUIDBitSet ? 4000 : 0) + (found.IsGroupIDBitSet ? 2000 : 0) + (found.IsStickyBitSet ? 1000 : 0) +
            (found.OwnerCanRead ? 400 : 0) + (found.OwnerCanWrite ? 200 : 0) + (found.OwnerCanExecute ? 100 : 0) +
            (found.GroupCanRead ? 40 : 0) + (found.GroupCanWrite ? 20 : 0) + (found.GroupCanExecute ? 10 : 0) +
            (found.OthersCanRead ? 4 : 0) + (found.OthersCanWrite ? 2 : 0) + (found.OthersCanExecute ? 1 : 0);
        return (short)mode;
    }

    /// <summary>The same, from a list's <c>rwxr-x---</c>.</summary>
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
