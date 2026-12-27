namespace Ssh.App;

/// <summary>An unknown host key: the UI decides whether to trust it.</summary>
public sealed class HostKeyQuestion
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string KeyType { get; init; }

    public required string Fingerprint { get; init; }

    /// <summary>
    /// Other key types known_hosts already holds for this host (friendly
    /// names, e.g. <c>RSA</c>). Non-empty means the server presented a type we
    /// have never seen for a host we know: the UI must say so.
    /// </summary>
    public IReadOnlyList<string> OtherKnownTypes { get; init; } = [];

    /// <summary>known_hosts is UTF-16 and is not written: the key counts for this connection only, and the UI must say so.</summary>
    public bool NotSaved { get; init; }

    /// <summary>What <see cref="PuttyHostKeys.Has"/> says of the key; null is nothing.</summary>
    public bool? KnownToPutty { get; init; }

    /// <summary>The line about PuTTY, for the terminal and for the RDP dialog; null is none.</summary>
    public string? PuttyLine => KnownToPutty switch
    {
        true => "PuTTY on this PC already trusts this key.",
        false => $"PuTTY on this PC has a different {KeyType} key for this host. This is expected only if the server's keys were changed on purpose.",
        null => null,
    };

    public bool Accept { get; set; }
}

/// <summary>
/// A host key that does not match the stored one: enough for the tab to word
/// its question and to replace the entry (PLAN.md 2.1).
/// </summary>
public sealed record ChangedHostKey(
    string Host,
    int Port,
    string KeyType,
    byte[] KeyBlob,
    string Offered,
    string Stored);
