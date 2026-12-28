namespace Ssh.App;

/// <summary>The options of one connection (PLAN.md 3.4, 3.5), with the settings already applied.</summary>
public sealed record ConnectOptions
{
    /// <summary>Zero turns keepalives off.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);

    public bool Compression { get; init; }

    /// <summary>
    /// Offer the older algorithms too, after the others (PLAN.md 3.4). This is for the target only: a jump host has its
    /// own <see cref="JumpHost.OlderAlgorithms"/>.
    /// </summary>
    public bool OlderAlgorithms { get; init; }

    /// <summary>Sent as <c>env</c> requests after <c>COLORTERM</c>; the server decides (AcceptEnv).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; init; } = [];

    /// <summary>One that fails is named, and the session stays.</summary>
    public IReadOnlyList<PortForward> Forwards { get; init; } = [];

    /// <summary>Null connects directly. The password is in <see cref="AuthRequest.ProxyPassword"/>.</summary>
    public ProxySetting? Proxy { get; init; }

    /// <summary>The command that serves the files (PLAN.md 7.1); empty is the server's own SFTP.</summary>
    public string FilesCommand { get; init; } = string.Empty;

    /// <summary>Null connects directly (PLAN.md 3.9).</summary>
    public JumpHost? Jump { get; init; }

    /// <summary>Off unless asked for (PLAN.md 3.10).</summary>
    public bool ForwardAgent { get; init; }

    /// <summary>Offers every agent key to the server; otherwise only the key that logged the session in (PLAN.md 3.10).</summary>
    public bool ForwardAllAgentKeys { get; init; }

    /// <summary>Where the server's X11 programs are shown (PLAN.md 3.11); null is off.</summary>
    public X11Display? X11 { get; init; }

    /// <summary>
    /// The limit for the TCP connect, each wait while connecting and the SFTP start. The app always uses 10 s; only
    /// tests set it shorter.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>A saved session used as a hop to the target; <paramref name="Via"/> is the hop before it.</summary>
public sealed record JumpHost(string Name, string Target, AuthRequest Auth, JumpHost? Via = null)
{
    /// <summary>Set by this hop's own session (PLAN.md 3.9), whatever the target's says.</summary>
    public bool OlderAlgorithms { get; init; }
}
