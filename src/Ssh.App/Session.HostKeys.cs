using System.Globalization;
using System.IO;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Ssh.App;

// The host keys: the check against known_hosts, the question about an unknown
// or changed one, and which types are asked for first.
public sealed partial class Session
{
    public static string DefaultKnownHostsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".ssh",
        "known_hosts");

    /// <summary>
    /// The tab's host-key question while this session is open; refused once it
    /// is disposed. The connection holds this, so it never holds the tab (F12-2).
    /// </summary>
    private bool AskHostKeyWhileOpen(HostKeyQuestion question) =>
        Volatile.Read(ref _askHostKey) is { } ask && ask(question);

    /// <summary>
    /// The keys of an open connection are renewed: the host key it began with goes on, whatever became of its entry, and
    /// no other does. Nobody can be asked now, the terminal is the shell's. A <c>@revoked</c> line still ends it.
    /// </summary>
    private static void VerifyRenewal(HostKeyEventArgs e, byte[] accepted, string host, int port, string knownHostsPath)
    {
        e.CanTrust = accepted.AsSpan().SequenceEqual(e.HostKey);
        try
        {
            if (KnownHosts.For(knownHostsPath).Check(host, port, e.HostKeyName, e.HostKey).State == KnownHostsState.Revoked)
            {
                e.CanTrust = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not to be read just now: the key was checked when the connection began.
        }
    }

    /// <summary>The shortest RSA host key that is taken, ssh's own limit (PLAN.md 2.1).</summary>
    private const int MinRsaHostKeyBits = 1024;

    private void VerifyHostKey(
        HostKeyEventArgs e,
        string host,
        int port,
        string knownHostsPath,
        Func<HostKeyQuestion, bool> askHostKey)
    {
        string display = DisplayHost(host, port);
        string keyType = e.HostKeyName;
        string fingerprint = "SHA256:" + e.FingerPrintSHA256;
        HostKeyAlgorithm = keyType;
        HostKeyFingerprint = fingerprint;
        HostKeyId = HostKeyIdOf(host, port, fingerprint);

        string friendly = FriendlyKeyType(keyType);
        if (friendly == "RSA" && e.KeyLength < MinRsaHostKeyBits)
        {
            // Before known_hosts: whoever can work out so short a key passes for the server, also with a key accepted once.
            e.CanTrust = false;
            _hostKeyReject = string.Create(
                CultureInfo.InvariantCulture,
                $"host key for {display} is RSA {e.KeyLength} bits, too short to be safe (at least {MinRsaHostKeyBits}) · the server needs a new host key");
            return;
        }

        KnownHosts hosts = KnownHosts.For(knownHostsPath);
        KnownHostsResult result;
        bool notSaved;
        try
        {
            result = hosts.Check(host, port, keyType, e.HostKey);
            notSaved = result.State == KnownHostsState.Unknown && hosts.CannotBeWritten();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            e.CanTrust = false;
            _hostKeyReject = $"cannot read known_hosts: {OneLine(ex.Message)}";
            return;
        }

        switch (result.State)
        {
            case KnownHostsState.Known:
                e.CanTrust = true;
                return;

            case KnownHostsState.Revoked:
                e.CanTrust = false;
                _hostKeyReject = $"host key for {display} is revoked ({friendly} {fingerprint})";
                return;

            case KnownHostsState.Changed:
                e.CanTrust = false;
                _changedHostKey = new ChangedHostKey(host, port, keyType, [.. e.HostKey], fingerprint, result.Fingerprint);
                _hostKeyReject =
                    $"host key changed for {display} — server sent {friendly} {fingerprint}, stored {result.Fingerprint}";
                return;

            default:
                var question = new HostKeyQuestion
                {
                    Host = host,
                    Port = port,
                    KeyType = friendly,
                    Fingerprint = fingerprint,
                    OtherKnownTypes = [.. KnownTypesOrEmpty(hosts, host, port)
                        .Where(type => type != KnownHosts.NormalizeKeyType(keyType))
                        .Select(FriendlyKeyType)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)],
                    NotSaved = notSaved,
                    KnownToPutty = PuttyHostKeys.Has(host, port, keyType, e.HostKey),
                };

                bool accepted;
                try
                {
                    accepted = askHostKey(question);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    accepted = false;
                }

                if (!accepted)
                {
                    e.CanTrust = false;
                    _hostKeyReject = $"host key for {display} was not trusted";
                    return;
                }

                if (question.OtherKnownTypes.Count > 0)
                {
                    NewHostKeys.Note(HostKeyId);
                }

                if (notSaved)
                {
                    e.CanTrust = true;
                    return;
                }

                try
                {
                    hosts.Append(host, port, keyType, e.HostKey);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    e.CanTrust = false;
                    _hostKeyReject = $"could not update known_hosts: {OneLine(ex.Message)}";
                    return;
                }

                e.CanTrust = true;
                return;
        }
    }

    /// <summary>
    /// What ssh(1) does: when known_hosts already holds keys for this host,
    /// ask for those types first, so a server that still has them presents one
    /// we can verify instead of a new type that could only be trusted blindly. An RSA
    /// key too short to be taken is no reason to ask for RSA: the server may have another.
    /// With none there, the types PuTTY has, so that the question can say whether it is the key PuTTY trusts.
    /// </summary>
    private static void PreferKnownHostKeyTypes(ConnectionInfo info, string host, int port, string knownHostsPath)
    {
        IReadOnlySet<string> known = KnownTypesOrEmpty(KnownHosts.For(knownHostsPath), host, port, MinRsaHostKeyBits);
        if (known.Count == 0)
        {
            known = PuttyHostKeys.KnownTypes(host, port, MinRsaHostKeyBits);
        }

        int position = 0;
        foreach (string name in AllowList.HostKey)
        {
            if (known.Contains(KnownHosts.NormalizeKeyType(name)) && info.HostKeyAlgorithms.ContainsKey(name))
            {
                info.HostKeyAlgorithms.SetPosition(name, position++);
            }
        }
    }

    private static IReadOnlySet<string> KnownTypesOrEmpty(KnownHosts hosts, string host, int port, int minRsaBits = 0)
    {
        try
        {
            return hosts.KnownTypes(host, port, minRsaBits: minRsaBits);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>();
        }
    }

    /// <summary>The key type as the sentences name it: <c>ED25519</c>, <c>RSA</c>, …</summary>
    public static string FriendlyKeyType(string keyType) => keyType switch
    {
        "ssh-ed25519" => "ED25519",
        var t when t.StartsWith("ecdsa-", StringComparison.Ordinal) => "ECDSA",
        "ssh-rsa" or "rsa-sha2-256" or "rsa-sha2-512" => "RSA",
        _ => keyType.ToUpperInvariant(),
    };
}
