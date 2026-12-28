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
    /// Asks the tab's host-key question while the session is open, and refuses once it is disposed. The connection
    /// holds this method, so it never holds the tab.
    /// </summary>
    private bool AskHostKeyWhileOpen(HostKeyQuestion question) =>
        Volatile.Read(ref _askHostKey) is { } ask && ask(question);

    /// <summary>
    /// For key renewal on an open connection: only the key it began with is accepted, whatever became of its entry.
    /// Nobody can be asked, as the terminal is the shell's. A <c>@revoked</c> line still ends it.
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
            // known_hosts cannot be read now, but the key was checked at connect.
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
            // This comes before known_hosts, as whoever can break so short a key can pose as the server, even if the
            // key was accepted before.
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
                _changedHostKey = new ChangedHostKey(host, port, keyType, [.. e.HostKey], fingerprint, result.Fingerprint) { TypeName = friendly };
                _hostKeyReject =
                    $"host key changed for {display} — server sent {friendly} {fingerprint}, stored {result.Fingerprint}";
                return;

            default:
                string[] others = [.. KnownTypesOrEmpty(hosts, host, port).Where(type => type != KnownHosts.NormalizeKeyType(keyType))];

                // Two ECDSA curves are both "ECDSA", so then their full names are shown.
                bool alike = others.Any(type => FriendlyKeyType(type) == friendly);
                string typeName = alike ? keyType : friendly;
                string[] otherTypes = [.. others.Select(type => alike ? type : FriendlyKeyType(type)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                bool? knownToPutty = PuttyHostKeys.Has(host, port, keyType, e.HostKey);
                if (otherTypes.Length > 0 && !_asksNewType)
                {
                    e.CanTrust = false;
                    _changedHostKey = new ChangedHostKey(host, port, keyType, [.. e.HostKey], fingerprint, string.Empty)
                    {
                        TypeName = typeName,
                        OtherKnownTypes = otherTypes,
                        KnownToPutty = knownToPutty,
                    };
                    _hostKeyReject =
                        $"new type of host key for {display} — server sent {typeName} {fingerprint}, known_hosts has {string.Join(", ", otherTypes)}";
                    return;
                }

                var question = new HostKeyQuestion
                {
                    Host = host,
                    Port = port,
                    KeyType = typeName,
                    Fingerprint = fingerprint,
                    OtherKnownTypes = otherTypes,
                    NotSaved = notSaved,
                    KnownToPutty = knownToPutty,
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
    /// As ssh(1) does, ask first for the key types that known_hosts holds, so the server's key can be verified instead
    /// of trusted blindly. A too short RSA key does not count. With none there, ask for PuTTY's types, so the question
    /// can say whether PuTTY trusts the key.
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

    public static string FriendlyKeyType(string keyType) => keyType switch
    {
        "ssh-ed25519" => "ED25519",
        var t when t.StartsWith("ecdsa-", StringComparison.Ordinal) => "ECDSA",
        "ssh-rsa" or "rsa-sha2-256" or "rsa-sha2-512" => "RSA",
        _ => keyType.ToUpperInvariant(),
    };
}
