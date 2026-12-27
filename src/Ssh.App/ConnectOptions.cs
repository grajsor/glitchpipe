namespace Ssh.App;

/// <summary>Per-connection options (PLAN.md 3.4, 3.5), already resolved against the settings.</summary>
public sealed record ConnectOptions
{
    /// <summary>Zero turns keepalives off.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Offer <c>zlib@openssh.com</c> before <c>none</c>.</summary>
    public bool Compression { get; init; }

    /// <summary>
    /// Offer the older algorithms too, after the others (PLAN.md 3.4). For the target alone: a jump host has its own
    /// (<see cref="JumpHost.OlderAlgorithms"/>).
    /// </summary>
    public bool OlderAlgorithms { get; init; }

    /// <summary>Sent as <c>env</c> requests after <c>COLORTERM</c>; the server decides (AcceptEnv).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; init; } = [];

    /// <summary>Started after login; one that fails is named and the session stays.</summary>
    public IReadOnlyList<PortForward> Forwards { get; init; } = [];

    /// <summary>Null connects directly. Its password travels in <see cref="AuthRequest.ProxyPassword"/>.</summary>
    public ProxySetting? Proxy { get; init; }

    /// <summary>The command that serves the files (PLAN.md 7.1); empty is the server's own SFTP.</summary>
    public string FilesCommand { get; init; } = string.Empty;

    /// <summary>Null connects directly; else the target is reached through this host (PLAN.md 3.9).</summary>
    public JumpHost? Jump { get; init; }

    /// <summary>Lend the server the local SSH agent (PLAN.md 3.10); off unless asked for.</summary>
    public bool ForwardAgent { get; init; }

    /// <summary>Offer every agent key; otherwise only the session's authenticated key.</summary>
    public bool ForwardAllAgentKeys { get; init; }

    /// <summary>Forward the server's X11 programs to this X server (PLAN.md 3.11); null is off.</summary>
    public X11Display? X11 { get; init; }

    /// <summary>
    /// The connection's timeout: the TCP connect, each wait for the server
    /// while connecting, and the file tab's SFTP start. The app always uses
    /// 10 s; only tests set it shorter, so a test that waits it out need not
    /// take 10 s (the 2026-12-14 slow-test findings, D).
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// A hop on the way to the target: a saved session's target and the auth it
/// connects with; <paramref name="Via"/> is the one before it.
/// </summary>
public sealed record JumpHost(string Name, string Target, AuthRequest Auth, JumpHost? Via = null)
{
    /// <summary>This host's own session allows older algorithms (PLAN.md 3.9), whatever the target's does.</summary>
    public bool OlderAlgorithms { get; init; }
}
