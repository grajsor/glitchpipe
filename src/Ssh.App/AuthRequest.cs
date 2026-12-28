using Renci.SshNet;

namespace Ssh.App;

public enum AuthKind
{
    Key,
    Password,
    Kerberos,
    Agent,
}

/// <summary>What the user chose in the connect form.</summary>
public sealed class AuthRequest
{
    public AuthKind Kind { get; init; }

    /// <summary>Empty for a key request means the OpenSSH default key.</summary>
    public string KeyPath { get; init; } = string.Empty;

    public string? Passphrase { get; set; }

    public string? Password { get; set; }

    /// <summary>
    /// Asks for an encrypted key's passphrase (display name, attempt); null
    /// cancels. Used only when the key is opened without a passphrase and the
    /// agent has no unlocked copy.
    /// </summary>
    public Func<string, int, string?>? AskPassphrase { get; set; }

    /// <summary>
    /// Asks for a password (attempt); null cancels. Used when no password is
    /// set, and again after the server refuses a saved or typed one.
    /// </summary>
    public Func<int, string?>? AskPassword { get; set; }

    /// <summary>
    /// Asks for the password as a keyboard-interactive prompt words it, given as to <see cref="AskKeyboardPrompt"/>:
    /// what the app takes for the password may be something else. <see cref="AskPassword"/> asks when it is not set.
    /// </summary>
    public Func<string, string?>? AskPasswordPrompt { get; set; }

    /// <summary>
    /// The server refused what it was given, <c>the password</c>, say, and asks once more: called before the next
    /// question. Not called for a password that it took and asks one more step after.
    /// </summary>
    public Action<string>? TryRefused { get; set; }

    /// <summary>The server let the login in. A question that is still open then has no use: a push was approved, say.</summary>
    public Action? LoggedIn { get; set; }

    /// <summary>
    /// The password saved for this login, null when there is none: the first
    /// answer when <see cref="Password"/> is empty. Called when the server asks,
    /// so after the host key is accepted, and never on the UI thread.
    /// </summary>
    public Func<string?>? SavedPassword { get; set; }

    /// <summary>What <see cref="SavedPassword"/> gave is about to be sent.</summary>
    public Action? SavedPasswordSent { get; set; }

    /// <summary>
    /// Whether a password that nobody is typing now may go to the server with this <see cref="Session.HostKeyId"/>
    /// (PLAN.md 2.4). No goes on to <see cref="AskPassword"/>, null ends the login. Not set, it may.
    /// </summary>
    public Func<string, bool?>? MaySendPassword { get; set; }

    /// <summary>
    /// Why <see cref="SavedPassword"/> is asked in a login that began with a key, as the terminal says it; empty when no
    /// key was offered. Set right before the call, on its thread.
    /// </summary>
    public string WhySavedPassword { get; set; } = string.Empty;

    /// <summary>
    /// <see cref="AskPassword"/> and <see cref="SavedPassword"/> are only for a server that wants a password after it
    /// accepted the key: a refused key goes back to the connection dialog, which has a field for the password.
    /// </summary>
    public bool PasswordAfterKeyOnly { get; init; }

    /// <summary>
    /// Asks for a further hidden keyboard-interactive prompt; null ends the login. The text is the server's, sanitized
    /// by <see cref="KeyboardInteractivePolicy.PromptText"/>, with <c>(user@host) </c> in front of its last line.
    /// </summary>
    public Func<string, string?>? AskKeyboardPrompt { get; set; }

    /// <summary>
    /// Asks for an echoed keyboard-interactive prompt, worded as for <see cref="AskKeyboardPrompt"/>; not set
    /// answers it empty, as this app did before stage 2.
    /// </summary>
    public Func<string, string?>? AskEchoedPrompt { get; set; }

    /// <summary>
    /// What a server says during its login, never empty: its banner and its keyboard-interactive
    /// instruction, once per request, sanitized by <see cref="KeyboardInteractivePolicy.LoginText"/>. Before it,
    /// why no default key is offered.
    /// </summary>
    public Action<string>? ShowLoginText { get; set; }

    /// <summary>
    /// The instruction of the keyboard-interactive request that asks now, sanitized as above: a page that asks has no
    /// terminal above its question. Empty when there is none, and while the password method asks.
    /// </summary>
    public string Instruction { get; set; } = string.Empty;

    /// <summary>Display names of the keys offered, for refusal messages.</summary>
    public IReadOnlyList<string> KeyPaths { get; set; } = [];

    /// <summary>
    /// For a proxy with a user (<see cref="ConnectOptions.Proxy"/>), on the target's request;
    /// <see cref="Session"/> hands it to the hop that dials the proxy. Never stored here.
    /// </summary>
    public string? ProxyPassword { get; set; }

    /// <summary>
    /// Makes the Kerberos context for a host; null means Windows SSPI
    /// (<see cref="SspiKerberosContext"/>). LiveTests put the fixture's realm here.
    /// </summary>
    public Func<string, IGssapiContext>? KerberosContext { get; init; }

    /// <summary>Delegate the Kerberos ticket to the server (PLAN.md 3.12); off unless asked for.</summary>
    public bool DelegateKerberos { get; init; }

    /// <summary>
    /// Drops the questions, which point at the tab that asked them: the
    /// connection's login methods keep this request, and a closed tab must not
    /// stay reachable through a connection its copy still uses (vetting F12-2).
    /// </summary>
    public void ForgetQuestions()
    {
        AskPassphrase = null;
        AskPassword = null;
        AskPasswordPrompt = null;
        TryRefused = null;
        LoggedIn = null;
        SavedPassword = null;
        SavedPasswordSent = null;
        MaySendPassword = _ => false;
        AskKeyboardPrompt = null;
        AskEchoedPrompt = null;
        ShowLoginText = null;
        ForgetSecrets();
    }

    /// <summary>
    /// Drops the plain secrets once the login can no longer read them; Duplicate
    /// and reconnect use <see cref="Session.PasswordUsed"/> and the like (D1).
    /// </summary>
    public void ForgetSecrets()
    {
        Passphrase = null;
        Password = null;
        ProxyPassword = null;
    }
}
