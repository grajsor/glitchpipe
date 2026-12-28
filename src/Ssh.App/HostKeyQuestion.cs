namespace Ssh.App;

/// <summary>The question about an unknown host key.</summary>
public sealed class HostKeyQuestion
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string KeyType { get; init; }

    public required string Fingerprint { get; init; }

    /// <summary>
    /// Other key types that known_hosts has for this host (e.g. <c>RSA</c>), for an RDP tab's jump host: the server
    /// sent a new type for a known host, and the dialog must say so. An SSH tab gets a <see cref="ChangedHostKey"/>.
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

/// <summary>
/// A host key that differs from the stored one, or is of a type that known_hosts does not have for a host it knows,
/// with what is needed to save it (PLAN.md 2.1).
/// </summary>
/// <param name="Stored">The stored key's fingerprint; empty for a new type.</param>
public sealed record ChangedHostKey(
    string Host,
    int Port,
    string KeyType,
    byte[] KeyBlob,
    string Offered,
    string Stored)
{
    /// <summary>The type as the card names it.</summary>
    public required string TypeName { get; init; }

    /// <summary>For a new type, the types that known_hosts has; else none.</summary>
    public IReadOnlyList<string> OtherKnownTypes { get; init; } = [];

    /// <summary>For a new type, the answer of <see cref="PuttyHostKeys.Has"/>.</summary>
    public bool? KnownToPutty { get; init; }
}
