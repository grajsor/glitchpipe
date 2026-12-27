using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>
/// Saved-session passwords in Windows Credential Manager (PLAN.md 2.4):
/// one generic credential per <c>user@host[:port]</c> (a remote desktop's:
/// <see cref="CredentialTargetOf"/>), persisted on this machine for this
/// Windows user and encrypted by Windows (DPAPI). Never in a file.
/// <c>SSH_CREDENTIAL_PREFIX</c> replaces the <c>ssh:</c> prefix for tests.
/// </summary>
public static class SavedPasswords
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public static string Prefix =>
        Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX") is { Length: > 0 } prefix ? prefix : "ssh:";

    public static string? Read(string target) => Read(target, static _ => true);

    /// <summary>
    /// The password an SSH tab uses without being told to (PLAN.md 2.4): only the one saved for exactly this
    /// user, host and port. Credential Manager's names ignore case, a server's users do not; and no user with
    /// a <c>:</c>, which would name a proxy's or a remote desktop's password.
    /// </summary>
    public static string? ReadForLogin(string user, string host, int port)
    {
        ArgumentException.ThrowIfNullOrEmpty(user);
        return user.Contains(':', StringComparison.Ordinal)
            ? null
            : Read(SavedSession.TargetOf(user, host, port), saved => saved.StartsWith(user + "@", StringComparison.Ordinal));
    }

    private static string? Read(string target, Func<string, bool> isFor)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!CredRead(Prefix + target, CredTypeGeneric, 0, out IntPtr pointer))
        {
            int error = Marshal.GetLastWin32Error();
            Trace("read", target, Result(error));
            return null;
        }

        Trace("read", target, "ok");
        try
        {
            NativeCredential credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            return credential.CredentialBlobSize == 0 || !isFor(credential.UserName ?? string.Empty)
                ? null
                : Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
        }
        finally
        {
            Free(pointer);
        }
    }

    /// <summary>How many times this app has saved a password: one that was refused may have been replaced since.</summary>
    public static int Writes => Volatile.Read(ref s_writes);

    private static int s_writes;

    /// <summary>Whether a password is saved, without making a copy of it.</summary>
    public static bool Exists(string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!CredRead(Prefix + target, CredTypeGeneric, 0, out IntPtr pointer))
        {
            Trace("read", target, Result(Marshal.GetLastWin32Error()));
            return false;
        }

        Trace("read", target, "ok");
        try
        {
            return Marshal.PtrToStructure<NativeCredential>(pointer).CredentialBlobSize > 0;
        }
        finally
        {
            Free(pointer);
        }
    }

    /// <summary>Gives a credential back to Windows, its password cleared first.</summary>
    private static void Free(IntPtr pointer)
    {
        NativeCredential credential = Marshal.PtrToStructure<NativeCredential>(pointer);
        if (credential.CredentialBlobSize > 0)
        {
            Marshal.Copy(new byte[credential.CredentialBlobSize], 0, credential.CredentialBlob, credential.CredentialBlobSize);
        }

        CredFree(pointer);
    }

    public static void Write(string target, string password)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrEmpty(password);
        IntPtr blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var credential = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = Prefix + target,
                CredentialBlobSize = password.Length * 2,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = target,
            };

            // Credential Manager can hold a name twice, in other capitals, and reads either one: once this one can be
            // written both go, or an old password could answer for it.
            bool twice = NameOf(target) is { } name && !string.Equals(name, target, StringComparison.Ordinal);
            bool written = CredWrite(ref credential, 0);
            if (written && twice)
            {
                Delete(target);
                written = CredWrite(ref credential, 0);
            }

            if (!written)
            {
                int error = Marshal.GetLastWin32Error();
                Trace("write", target, Result(error));
                throw new Win32Exception(error, "the password could not be saved in Credential Manager");
            }

            Interlocked.Increment(ref s_writes);
            Trace("write", target, "ok");
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(blob);
        }
    }

    /// <summary>The user name an entry was saved with, which is its target as it was written; null when there is none.</summary>
    private static string? NameOf(string target)
    {
        if (!CredRead(Prefix + target, CredTypeGeneric, 0, out IntPtr pointer))
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStructure<NativeCredential>(pointer).UserName;
        }
        finally
        {
            Free(pointer);
        }
    }

    public static void Delete(string target)
    {
        for (int found = 0; found < 8 && DeleteOne(target); found++)
        {
            // Again: the same name in other capitals would come back.
        }
    }

    private static bool DeleteOne(string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!CredDelete(Prefix + target, CredTypeGeneric, 0))
        {
            int error = Marshal.GetLastWin32Error();
            Trace("delete", target, Result(error));
            if (error != ErrorNotFound)
            {
                throw new Win32Exception(error, "the saved password could not be removed");
            }

            return false;
        }

        Trace("delete", target, "ok");
        return true;
    }

    /// <summary>
    /// <c>SSH_CREDENTIAL_TRACE=&lt;file&gt;</c>: one line per Credential Manager
    /// call, naming only the target and the result. A failed delete that a test
    /// never saw is what leaves the old target behind (2026-12-01); no secret
    /// is ever written.
    /// </summary>
    private static void Trace(string what, string target, string result)
    {
        if (Environment.GetEnvironmentVariable("SSH_CREDENTIAL_TRACE") is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            File.AppendAllText(
                path,
                string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:O} {what} {target} {result}\n"));
        }
        catch (IOException)
        {
            // A trace that cannot be written must not break credential handling.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Result(int error) =>
        error == ErrorNotFound ? "not-found" : string.Create(CultureInfo.InvariantCulture, $"error {error}");

    /// <summary>
    /// After an edit saved <paramref name="original"/> as <paramref name="updated"/>:
    /// a changed target takes its saved password along, and switching to key
    /// auth forgets it, unless another password session in
    /// <paramref name="sessions"/> (the list as saved) still uses the old target.
    /// </summary>
    public static void Follow(SavedSession original, SavedSession updated, IReadOnlyList<SavedSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(updated);
        ForgetUnusedProxy(original, sessions);
        if (original.Auth != SavedSessionAuth.Password)
        {
            return;
        }

        string originalTarget = CredentialTargetOf(original, sessions);
        string updatedTarget = CredentialTargetOf(updated, sessions);
        bool moved = !string.Equals(originalTarget, updatedTarget, StringComparison.OrdinalIgnoreCase);
        if (updated.Auth == SavedSessionAuth.Password && moved && Read(originalTarget) is { } kept)
        {
            Write(updatedTarget, kept);
        }

        if (moved || updated.Auth != SavedSessionAuth.Password)
        {
            ForgetUnused(originalTarget, sessions);
        }
    }

    private const string Via = " via ";

    // A host has no space in it, so no jump host reads as this.
    private const string ViaGateway = Via + "gateway ";

    /// <summary>
    /// The Credential Manager target a session's own password lives under. A remote desktop's (<c>rdp:</c>) ends
    /// in its jump host, <c> via jump:port</c>, as its line in rdp_known_hosts does (PLAN.md 3.13), or in its RD
    /// Gateway, <c> via gateway gw:port</c>: the same private address behind two of them is two computers. The jump host's address is the one it has in
    /// <paramref name="sessions"/>; for one that is not there its name stands in, after a <c>?</c> no address has.
    /// </summary>
    public static string CredentialTargetOf(SavedSession session, IReadOnlyList<SavedSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sessions);
        if (session.Protocol != SessionProtocol.Rdp)
        {
            return session.Target;
        }

        if (session.Jump.Length == 0)
        {
            return session.RdpCredentialTarget + (session.Rdp.Gateway.Length > 0 ? ViaGateway + session.Rdp.GatewayAddress : string.Empty);
        }

        return session.RdpCredentialTarget + Via + (sessions.FirstOrDefault(other => Same(other.Name, session.Jump)) is { } jump
            ? string.Create(CultureInfo.InvariantCulture, $"{(jump.Host.Contains(':', StringComparison.Ordinal) ? $"[{jump.Host}]" : jump.Host)}:{jump.Port}")
            : "?" + session.Jump);
    }

    /// <summary>
    /// The name without the jump host, which every remote desktop's password had before 2026-12-24; null when there is
    /// none in it. Behind a gateway there never was a shorter one: that name is the computer's here.
    /// </summary>
    private static string? OlderTargetOf(string target)
    {
        const string rdp = "rdp:";
        if (!target.StartsWith(rdp, StringComparison.Ordinal))
        {
            return null;
        }

        // Behind the host: a user may have " via " in it, or an @, but no colon.
        int colon = target.IndexOf(':', rdp.Length);
        int host = target.LastIndexOf('@', colon < 0 ? target.Length - 1 : colon);
        int via = host < 0 ? -1 : target.IndexOf(Via, host, StringComparison.Ordinal);
        return via < 0 || target.AsSpan(via).StartsWith(ViaGateway, StringComparison.Ordinal) ? null : target[..via];
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Once, at the first start of a version that has the jump host in the name: each password under the older
    /// name gets the new one, when all saved sessions with that user, host and port go one way. When they go
    /// several ways nobody can tell whose it is, and it goes; a session without a jump host keeps its name.
    /// </summary>
    public static void NameJumpHosts(IReadOnlyList<SavedSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        foreach (IGrouping<string, SavedSession> same in sessions
            .Where(session => session.Protocol == SessionProtocol.Rdp)
            .GroupBy(session => session.RdpCredentialTarget, StringComparer.OrdinalIgnoreCase))
        {
            if (same.Any(session => session.Jump.Length == 0) || Read(same.Key) is not { } kept)
            {
                continue;
            }

            string[] ways = [.. same.Select(session => CredentialTargetOf(session, sessions)).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (ways is [{ } way])
            {
                Write(way, kept); // over one that is there: only an older version, used since, writes the older name
            }

            Delete(same.Key);
        }
    }

    /// <summary>Removes <paramref name="target"/>'s password unless a remaining password session still uses it.</summary>
    public static void ForgetUnused(string target, IReadOnlyList<SavedSession> remaining)
    {
        if (!IsUsed(target, remaining))
        {
            Delete(target);
        }
    }

    /// <summary>Whether a password session in <paramref name="remaining"/> uses <paramref name="target"/>'s password.</summary>
    public static bool IsUsed(string target, IReadOnlyList<SavedSession> remaining)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(remaining);

        // The host first: with 2,000 sessions making every name takes a while.
        return remaining.Any(session => session.Auth == SavedSessionAuth.Password &&
                                        target.Contains(session.Host, StringComparison.OrdinalIgnoreCase) &&
                                        Same(CredentialTargetOf(session, remaining), target));
    }

    /// <summary>
    /// <paramref name="session"/> was deleted or moved to another address: the password of the address it had goes,
    /// a session's with another method too (a refused key goes on to it, PLAN.md 2.4), unless one of
    /// <paramref name="others"/> still logs in with it (4.1). <paramref name="before"/> is the list it was in.
    /// </summary>
    public static void ForgetLeft(SavedSession session, IReadOnlyList<SavedSession> before, IReadOnlyList<SavedSession> others)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(others);
        string target = CredentialTargetOf(session, before);
        if (NameOf(target) is { } name && (session.Auth == SavedSessionAuth.Password || LogsInWith(session)) &&
            !others.Any(other => Same(other.Host, session.Host) && LogsInWith(other)))
        {
            ForgetUnused(target, others);
        }

        // As ReadForLogin: a server's users do not ignore case.
        bool LogsInWith(SavedSession one) => one.Protocol == SessionProtocol.Ssh && Same(one.Target, target) &&
            name.StartsWith(one.EffectiveUser + "@", StringComparison.Ordinal);
    }

    /// <summary>
    /// The saved sessions changed from <paramref name="before"/> to <paramref name="after"/>: a remote desktop's
    /// password goes along when its jump host's address changed. Not <paramref name="except"/>'s: its own Save
    /// decides about it.
    /// </summary>
    public static void FollowJumpHosts(IReadOnlyList<SavedSession> before, IReadOnlyList<SavedSession> after, string except = "")
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        (_, List<string> failed) = Follow(before, after, except);
        if (failed.Count > 0)
        {
            throw new Win32Exception(0, $"the password for {string.Join(", ", failed)} could not be saved in Credential Manager");
        }
    }

    private static (List<string> Moved, List<string> Failed) Follow(IReadOnlyList<SavedSession> before, IReadOnlyList<SavedSession> after, string except)
    {
        List<string> moved = [];
        List<string> failed = [];
        SavedSession[] changed = [.. before.Except(after), .. after.Except(before)];
        foreach (SavedSession session in after)
        {
            if (session is not { Protocol: SessionProtocol.Rdp, Jump.Length: > 0 } || Same(session.Name, except) ||
                !changed.Any(other => Same(other.Name, session.Jump)) ||
                before.FirstOrDefault(other => Same(other.Name, session.Name)) is not { Protocol: SessionProtocol.Rdp, Jump.Length: > 0 } was)
            {
                continue;
            }

            string from = CredentialTargetOf(was, before);
            string to = CredentialTargetOf(session, after);
            if (Same(from, to) || Read(from) is not { } kept)
            {
                continue;
            }

            // One refusal does not keep the others back.
            try
            {
                bool write = !Exists(to);
                if (write)
                {
                    Write(to, kept);
                }

                ForgetUnused(from, after);
                if (write)
                {
                    moved.Add(to);
                }
            }
            catch (Win32Exception)
            {
                failed.Add(to);
            }
        }

        // Two sessions can have one computer.
        return (moved, [.. failed.Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// The list came from an import or the backup: a remote desktop's password that waited under the name of a
    /// jump host nobody had (<c>via ?name</c>) goes along with the one that is there again. The names they have now.
    /// </summary>
    public static (List<string> Moved, List<string> Failed) FollowReturnedJumpHosts(IReadOnlyList<SavedSession> sessions) =>
        Follow([.. sessions.Where(session => session.Protocol == SessionProtocol.Rdp)], sessions, except: string.Empty);

    /// <summary>
    /// The password an export file has for <paramref name="target"/>. A file made before 2026-12-24 has a remote
    /// desktop's under its older name: taken when all sessions in the file with that user, host and port
    /// go one way, through the jump host in <paramref name="target"/> or one the file does not have.
    /// </summary>
    public static string? FromFile(IReadOnlyDictionary<string, string> passwords, string target, IReadOnlyList<SavedSession> file)
    {
        ArgumentNullException.ThrowIfNull(passwords);
        if (passwords.TryGetValue(target, out string? password))
        {
            return password;
        }

        if (OlderTargetOf(target) is not { } older || !passwords.TryGetValue(older, out password))
        {
            return null;
        }

        string[] ways = [.. file.Where(session => session.Protocol == SessionProtocol.Rdp && Same(session.RdpCredentialTarget, older))
            .Select(session => CredentialTargetOf(session, file))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        return ways is [{ } way] && (Same(way, target) || way.AsSpan(older.Length).StartsWith(Via + "?", StringComparison.Ordinal)) ? password : null;
    }

    /// <summary>
    /// Removes the saved password of <paramref name="session"/>'s proxy
    /// (<c>ssh:proxy:user@host:port</c>) or RD Gateway (<c>ssh:gateway:…</c>)
    /// unless a session in <paramref name="remaining"/> still uses that one and user.
    /// </summary>
    public static void ForgetUnusedProxy(SavedSession session, IEnumerable<SavedSession> remaining)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (WayTargetOf(session) is { } target && !remaining.Any(other => WayTargetOf(other) is { } used && Same(used, target)))
        {
            Delete(target);
        }
    }

    /// <summary>
    /// The Credential Manager target of what a session goes through and logs in to on the way: its proxy, a remote
    /// desktop's gateway. Null when there is none, or it has no user of its own.
    /// </summary>
    public static string? WayTargetOf(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.ParsedProxy is { User.Length: > 0 } proxy ? proxy.CredentialTarget
            : session.GatewayCredentialTarget is { Length: > 0 } gateway ? gateway
            : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
