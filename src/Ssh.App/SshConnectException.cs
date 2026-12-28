namespace Ssh.App;

/// <summary>
/// Why a connect failed, for the code that decides what happens next. The message is for the user and its words may
/// change.
/// </summary>
public enum ConnectFailure
{
    /// <summary>Failures that are only shown, e.g. an unreadable key, a host key, the network or a proxy.</summary>
    Other,

    /// <summary>The address did not answer in time.</summary>
    TimedOut,

    /// <summary>The server does not take this login method.</summary>
    NotOffered,

    /// <summary>The server refused the login: a key, a code, Kerberos, or several of them.</summary>
    Refused,

    /// <summary>The server refused the login, and the password was all it was sent.</summary>
    PasswordRefused,

    /// <summary>The server took one step of the login and refused the next, or wants one more.</summary>
    StepRefused,

    /// <summary>A question of the server's had no answer: nobody gave one in time, or it was cancelled.</summary>
    NoAnswer,

    /// <summary>The server closed the connection during the login, after too many tries, say.</summary>
    ClosedOverLogin,
}

/// <summary>A connect failure already reduced to one user-facing line.</summary>
public sealed class SshConnectException : Exception
{
    public SshConnectException()
    {
    }

    public SshConnectException(string message)
        : base(message)
    {
    }

    public SshConnectException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ConnectFailure Failure { get; init; }

    /// <summary>The concrete encrypted key the user must unlock, when known.</summary>
    public string? KeyPath { get; init; }

    /// <summary>
    /// The server's key when it differs from the stored one or is of a new type for a known host, so the tab can offer to
    /// save it (PLAN.md 2.1). Null for other failures.
    /// </summary>
    public ChangedHostKey? ChangedHostKey { get; init; }

    /// <summary>
    /// A key was refused or there is no default one, and a password may still work, so the UI can ask for it, as ssh(1)
    /// does.
    /// </summary>
    public bool PasswordAllowed { get; init; }

    /// <summary>False once the server accepted the login and only the shell failed.</summary>
    public bool LoginFailed { get; init; }

    /// <summary>
    /// The server did not refuse the password: a later step (a code, say) failed, the user cancelled a later question,
    /// or the server was full or going down.
    /// </summary>
    public bool PasswordNotRefused { get; init; }

    /// <summary>The server refused a key and then just cut the line, perhaps for that reason.</summary>
    public bool CutAfterKey { get; init; }

    /// <summary>The user cancelled a login question (passphrase or password).</summary>
    public bool Cancelled { get; init; }

    /// <summary>
    /// Trying again later may work. False for refusals (login, host key, algorithms), and once
    /// <see cref="CutAfterKey"/> repeats.
    /// </summary>
    public bool Retryable { get; set; }

    /// <summary>
    /// Allowing older algorithms in the target's session would help. False for a jump host, whose session the message
    /// names.
    /// </summary>
    public bool OlderWouldHelp { get; init; }

    /// <summary>The jump host whose own connection failed. Null when the target's failed, or the way to a host.</summary>
    public JumpHost? Hop { get; init; }
}
