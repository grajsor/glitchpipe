namespace Ssh.App;

/// <summary>The question about an unknown host key.</summary>
public sealed class HostKeyQuestion
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string KeyType { get; init; }

    public required string Fingerprint { get; init; }

    /// <summary>
    /// Other key types that known_hosts has for this host (e.g. <c>RSA</c>). If there are any, the server sent a new
    /// type for a known host, and the UI must say so.
    /// </summary>
    public IReadOnlyList<string> OtherKnownTypes { get; init; } = [];

    /// <summary>known_hosts is UTF-16 and is not written, so the key counts for this connection only. The UI must say so.</summary>
    public bool NotSaved { get; init; }

    /// <summary>The answer of <see cref="PuttyHostKeys.Has"/>; null when PuTTY has nothing.</summary>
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

/// <summary>A host key that differs from the stored one, with what is needed to replace it (PLAN.md 2.1).</summary>
public sealed record ChangedHostKey(
    string Host,
    int Port,
    string KeyType,
    byte[] KeyBlob,
    string Offered,
    string Stored);
