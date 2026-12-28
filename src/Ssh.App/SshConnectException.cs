namespace Ssh.App;

/// <summary>
/// What ended a connect, for the code that decides what happens next. Set where the sentence is made; the sentence
/// is for the user, and its words may change.
/// </summary>
public enum ConnectFailure
{
    /// <summary>Whatever is only shown, as nothing goes by it: a key that cannot be read, a host key, the network, a proxy's refusal.</summary>
    Other,

    /// <summary>Nobody answered in time at the address.</summary>
    TimedOut,

    /// <summary>The server does not take this way to log in.</summary>
    NotOffered,

    /// <summary>The server refused the login: a key, a code, Kerberos, or several of them.</summary>
    Refused,

    /// <summary>The server refused the login, and the password was all it was sent.</summary>
    PasswordRefused,

    /// <summary>The server took one step of the login and refused the next, or wants one more.</summary>
    StepRefused,

    /// <summary>A question of the server's had no answer: nobody gave one in time, or it was cancelled.</summary>
    NoAnswer,

    /// <summary>The server closed the connection over the login, too many tries, say.</summary>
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

    /// <summary>What it was; <see cref="ConnectFailure.Other"/> when nothing goes by it.</summary>
    public ConnectFailure Failure { get; init; }

    /// <summary>The concrete encrypted key the user must unlock, when known.</summary>
    public string? KeyPath { get; init; }

    /// <summary>
    /// The key the server sent when it does not match the stored one, so the tab
    /// can offer to replace it (PLAN.md 2.1); null for every other failure.
    /// </summary>
    public ChangedHostKey? ChangedHostKey { get; init; }

    /// <summary>
    /// The server refused the key, or there is no default one, and a password (or
    /// keyboard-interactive) may still work, so the UI can ask for one, as ssh(1) does.
    /// </summary>
    public bool PasswordAllowed { get; init; }

    /// <summary>The login did not go through, for whatever reason; false once the server took it and only the shell failed.</summary>
    public bool LoginFailed { get; init; }

    /// <summary>
    /// The server did not say no to the password it was sent: it took it and wanted one more step, a code, say, which
    /// failed, or the user ended the login at a question after it, or the server had no room or was going down.
    /// </summary>
    public bool PasswordNotRefused { get; init; }

    /// <summary>The server refused a key and then only cut the line, which may have been for that.</summary>
    public bool CutAfterKey { get; init; }

    /// <summary>The user cancelled a login question (passphrase or password).</summary>
    public bool Cancelled { get; init; }

    /// <summary>
    /// The server could not be reached or the connection broke: trying again
    /// later may work. False for refusals (auth, host key, algorithms), and set so
    /// once a login's <see cref="CutAfterKey"/> repeats itself.
    /// </summary>
    public bool Retryable { get; set; }

    /// <summary>
    /// The server was refused for its algorithms, and the target's session would reach it if it allowed the older ones.
    /// False for a jump host: that is another session's choice, which the message names.
    /// </summary>
    public bool OlderWouldHelp { get; init; }

    /// <summary>The jump host whose own connection failed; null when it was the target's, or the way to a host failed.</summary>
    public JumpHost? Hop { get; init; }
}
