using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>
/// Saved-session passwords in Windows Credential Manager (PLAN.md 2.4):
/// one generic credential per <c>user@host[:port]</c>, persisted on this
/// machine for this Windows user and encrypted by Windows (DPAPI). Never in a
/// file. <c>SSH_CREDENTIAL_PREFIX</c> replaces the <c>ssh:</c> prefix for tests.
/// </summary>
public static class SavedPasswords
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public static string Prefix =>
        Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX") is { Length: > 0 } prefix ? prefix : "ssh:";

    public static string? Read(string target)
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
            return credential.CredentialBlobSize == 0
                ? null
                : Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public static bool Exists(string target) => Read(target) is not null;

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
            if (!CredWrite(ref credential, 0))
            {
                int error = Marshal.GetLastWin32Error();
                Trace("write", target, Result(error));
                throw new Win32Exception(error, "the password could not be saved in Credential Manager");
            }

            Trace("write", target, "ok");
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(blob);
        }
    }

    public static void Delete(string target)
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

            return;
        }

        Trace("delete", target, "ok");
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

        string originalTarget = CredentialTargetOf(original);
        string updatedTarget = CredentialTargetOf(updated);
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

    /// <summary>The Credential Manager target a session's own password lives under (RDP under <c>rdp:</c>).</summary>
    public static string CredentialTargetOf(SavedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Protocol == SessionProtocol.Rdp ? session.RdpCredentialTarget : session.Target;
    }

    /// <summary>Removes <paramref name="target"/>'s password unless a remaining password session still uses it.</summary>
    public static void ForgetUnused(string target, IEnumerable<SavedSession> remaining)
    {
        if (!remaining.Any(session => session.Auth == SavedSessionAuth.Password &&
                                      string.Equals(CredentialTargetOf(session), target, StringComparison.OrdinalIgnoreCase)))
        {
            Delete(target);
        }
    }

    /// <summary>
    /// Removes the saved password of <paramref name="session"/>'s proxy
    /// (<c>ssh:proxy:user@host:port</c>) unless a session in
    /// <paramref name="remaining"/> still uses that proxy and user.
    /// </summary>
    public static void ForgetUnusedProxy(SavedSession session, IEnumerable<SavedSession> remaining)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.ParsedProxy is not { User.Length: > 0 } proxy)
        {
            return;
        }

        if (!remaining.Any(other => other.ParsedProxy is { } used &&
                                    string.Equals(used.CredentialTarget, proxy.CredentialTarget, StringComparison.OrdinalIgnoreCase)))
        {
            Delete(proxy.CredentialTarget);
        }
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
        public string UserName;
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
